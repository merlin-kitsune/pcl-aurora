'由 prepare.py 仅加入隔离版测试程序集。
Friend Module ModpackProbe
    Private ReadOnly Home As String = Environment.GetEnvironmentVariable("PCL_PERF") & "\"
    Private ReadOnly Root As String = Home & "game\versions\managed\"
    Private ReadOnly Token As CancellationToken = CancellationToken.None
    Private WarningAnswer As Integer = 2
    Private WarningCount As Integer
    Private Calls As Integer
    Public ArchivePath As String
    Public Function Api(Address As String, Optional Method As HttpMethod = Nothing, Optional Content As String = Nothing,
                        Optional ContentType As String = Nothing) As JToken
        Interlocked.Increment(Calls)
        If Address.Contains("unavailable0") Then Throw New IOException("mock first project batch")
        Return DlModRequest(Environment.GetEnvironmentVariable("BENCH_URL") & New Uri(Address).PathAndQuery, Method, Content, ContentType)
    End Function
    Public Function Prompt(Caption As String, Optional Title As String = "", Optional Button1 As String = "",
                           Optional Button2 As String = "", Optional Button3 As String = "", Optional IsWarn As Boolean = False) As Integer
        If Title = "关联已安装的整合包" OrElse Title = "确认关联整合包" Then Return 1
        If Title = "整合包更新可能损坏存档" Then
            Verify(IsWarn AndAlso Caption.Contains("存档"), "warning required")
            WarningCount += 1
            Return WarningAnswer
        End If
        If Title = "整合包文件冲突" OrElse Title = "预览整合包更新" Then Return 1
        Throw New Exception(Title)
    End Function
    Friend Sub Choose(data As MyMsgPack.Request)
        If data.RetryBackup Then Throw New Exception("unexpected backup failure")
        If data.Plan.HighRisk AndAlso Prompt("存档", "整合包更新可能损坏存档", "确认", "取消", IsWarn:=True) <> 1 Then
            Throw New OperationCanceledException()
        End If
    End Sub
    Private Function ReadPack(Name As String) As ModpackInfo
        Return ModpackArchive.Read(Home & Name & ".mrpack", Nothing, Nothing, Token)
    End Function
    Private Function ReadLocal(Name As String) As String
        Return File.ReadAllText(Root & Name)
    End Function
    Private Sub Verify(Condition As Boolean, Description As String)
        If Not Condition Then Throw New Exception("整合包测试失败 " & Description)
    End Sub
    Private Sub Mark(Value As String)
        File.AppendAllText(Home & "measure.tsv", Value & vbLf)
    End Sub
    Private Function Change(Name As String) As ModpackPlan
        Return ModpackPlan.Create(Root, ReadPack(Name), "1.21.1 · 原版", Function(p) True, Function(p) False, Token)
    End Function

    Private Sub Press(button As MyButton)
        button.RaiseEvent(New MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) With {.RoutedEvent = UIElement.MouseLeftButtonDownEvent})
        button.RaiseEvent(New MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) With {.RoutedEvent = UIElement.MouseLeftButtonUpEvent})
    End Sub

    Private Sub ReviewIdentity()
        Verify(ModpackProgress.DownloadGroup("下载资源文件（副加载器）") = "游戏和加载器" AndAlso
               ModpackProgress.DownloadGroup("下载资源文件索引（副加载器）") = "游戏和加载器" AndAlso
               ModpackProgress.DownloadGroup("下载整合包资源") = "包内资源" AndAlso
               ModpackProgress.DownloadGroup("下载整合包文件") = "原始整合包", "pack vs vanilla downloads")
        Dim applying As New ModpackProgress()
        applying.BeginCommit(Token)
        Verify(Not applying.CanCancel AndAlso Not applying.TryRequestCancel(), "late cancellation during publish")
        Dim cancelFirst As New ModpackProgress()
        Verify(cancelFirst.TryRequestCancel(), "cancel before publish")
        Try
            cancelFirst.BeginCommit(Token)
            Throw New Exception("published after accepted cancellation")
        Catch ex As OperationCanceledException
        End Try
        Dim sharedRoot = Home & "game/versions/linked-world/"
        ReadPack("review-1").Associate(sharedRoot, False, Token)
        Dim proposed = ReadPack("review-1")
        proposed.Files.Add(New ModpackFile With {.Path = "saves/Template/datapacks/world.zip", .Hash = New String("a"c, 40)})
        Dim keepWorld = ModpackPlan.Review(sharedRoot, proposed, "1.21.1 · 原版", Token, Nothing, Nothing)
        Verify(keepWorld.Rows.Any(Function(r) r.Status.Contains("未关联的世界")), "preserve untracked linked world before probing it")
        keepWorld.Target.Save(sharedRoot)
        Dim removeWorld = ModpackPlan.Review(sharedRoot, ReadPack("review-1"), "1.21.1 · 原版", Token, Nothing, Nothing)
        Verify(removeWorld.Rows.Any(Function(r) r.Path = "saves/Template/datapacks/world.zip" AndAlso r.Status.Contains("本地保留")),
               "unowned shared world still preserved when no longer listed")
        Dim installRoot = Home & "mcp-progress/"
        Directory.CreateDirectory(installRoot)
        Dim local = ReadPack("review-1")
        McpPackFiles.SelectFiles(local, False)
        Dim samples As New List(Of String)
        McpPackFiles.Populate(local, Home & "review-1.mrpack", installRoot, New Dictionary(Of String, String), Token,
            Sub(stageName, done, total)
                Verify(total = 4, "MCP progress count")
                samples.Add(stageName & done)
            End Sub)
        Verify(String.Join(",", samples) = "写入文件0,写入文件1,写入文件2,写入文件3,写入文件4,校验文件0,校验文件1,校验文件2,校验文件3,校验文件4", "MCP progress before completion")
        Dim folder = Home & "game/versions/reviewed/"
        ReadPack("review-1").Associate(folder, False, Token)
        File.WriteAllText(folder & "config/a.cfg", "local")
        File.Delete(folder & "config/b.cfg")
        File.Copy(Home & "sky-new.jar", folder & "mods/sky-1.jar", True)
        Dim archive = ReadPack("review-2")
        Dim replan As Func(Of ModpackPlan, ModpackPlan) = Function(last) ModpackPlan.Review(folder, archive, "1.21.1 · 原版", Token, Nothing, last)
        Dim first = replan(Nothing)
        Verify(first.Choices.Count = 3 AndAlso first.Choices.Where(Function(c) c.IsOptional).Count() = 1, "two conflicts + optional")
        For Each item In first.Choices
            item.Selected = Not item.IsOptional
        Next
        Dim second = replan(first)
        Dim paths As New Dictionary(Of String, String) From {{"mods/sky-2.jar", Home & "sky-new.jar"}}
        Verify(second.IdentifyDownloads(paths, Token, archive), "identity changed")
        Dim third = replan(second)
        Verify(third.Choices.Count = 4 AndAlso third.Choices.Single(Function(c) c.NewlyDetected).Path.Contains("sky-1.jar") AndAlso
               third.Choices.Where(Function(c) c.Selected).Count() = 2 AndAlso third.RequiresConfirmationAfter(second), "new choice skipped")
        Dim retry As New MyMsgPack(New MyMsgPack.Request With {.Plan = third, .RetryBackup = True, .InstanceName = "reviewed"})
        Verify(retry.Groups.SelectedIndex = 0 AndAlso retry.Items.Items.Count = third.Rows.Count AndAlso
               retry.SkipAll.Visibility = Visibility.Collapsed AndAlso retry.SelectGroup.Visibility = Visibility.Collapsed AndAlso
               retry.SkipGroup.Visibility = Visibility.Collapsed AndAlso retry.SkipWorlds.Visibility = Visibility.Visible, "backup retry only")
        third.Choices.First(Function(c) c.IsOptional).Selected = True
        Dim final = replan(third)
        Verify(final.Downloads.Single().Path = "config/more.ini" AndAlso Not replan(final).RequiresConfirmationAfter(final), "only selected extra")
        File.WriteAllText(Home & "optional", "more")
        paths.Add("config/more.ini", Home & "optional")
        ModpackStore.Apply(final, paths, Nothing, Sub() Verify(True, ""), Token, "")
        Verify(Not File.Exists(folder & "mods/sky-2.jar") AndAlso File.Exists(folder & "mods/sky-1.jar") AndAlso
               File.ReadAllText(folder & "config/more.ini") = "more" AndAlso File.ReadAllText(folder & "config/b.cfg") = "new", "keep modified rename")
        Mark("optional change, renamed Mod ID, new conflict excluded from previous consent OK")
    End Sub

    Private Async Function ExerciseReview() As Task
        Dim status As New ModpackProgress()
        Using finish As New ManualResetEventSlim(False)
            Dim job As New LoaderTask(Of Integer, Integer)("progress sample", Sub(worker) finish.Wait(5000))
            job.Start(1)
            status.DirectTransfer(100, -1, True)
            Dim address = {"https://example.invalid/fixture"}
            Dim network As New NetFile(address, Home & "support.jar", Nothing) With {.State = NetState.Finished, .FileSize = 24, .DownloadDone = 24}
            Dim recheck As New NetFile(address, network.LocalPath, Nothing) With {.State = NetState.Finished, .IsCopy = True}
            Dim cached As New NetFile(address, Home & "cached.jar", Nothing) With {.State = NetState.Finished, .IsCopy = True}
            status.Watch(New LoaderDownload("下载支持库", {network}) With {.State = LoadState.Finished})
            status.Watch(New LoaderDownload("重复核对支持库", {recheck, cached}) With {.State = LoadState.Finished})
            status.Attach(job)
            Try
                For Each stage In {"写入文件", "校验文件"}
                    status.Report(stage, 2, 4)
                    For n = 1 To 60
                        Await Task.Delay(20)
                        If status.Current.Stage = stage Then Exit For
                    Next
                    Dim report As New JObject()
                    status.AddReport(report)
                    Dim download = report("download")
                    Verify(CLng(download("totalBytes")) = 124 AndAlso CLng(download("bytes")) = 124 AndAlso
                           CInt(download("cached")) = 1 AndAlso CInt(download("files")) = 3, "chunked download and cached recheck accounting")
                    Dim part = report("installation")
                    Verify(CStr(part("phase")) = If(stage = "写入文件", "write", "verify") AndAlso
                           CInt(part("completed")) = 2 AndAlso CInt(part("total")) = 4, "MCP install phase before completion")
                Next
            Finally
                finish.Set()
            End Try
            For n = 1 To 60
                Await Task.Delay(20)
                If status.FinalPublished Then Exit For
            Next
            Verify(status.FinalPublished, "install phase settled")
        End Using
        Dim source = ReadPack("v2")
        Dim again As Func(Of ModpackPlan, ModpackPlan) = Function(previous) ModpackPlan.Review(Root, source, "1.21.1 · 原版", Token, Nothing, previous)
        Dim plan = again(Nothing)
        Verify(plan.Choices.Any(Function(c) Not c.IsOptional) AndAlso Not plan.Choices.Any(Function(c) c.Selected), "initial skip")
        plan.Choices.First().Selected = True
        Dim revised = again(plan)
        Verify(revised.Choices.First().Selected AndAlso Not again(revised).RequiresConfirmationAfter(revised), "stable consent")
        Dim previousWindow = FrmMain
        FrmMain = New FormMain()
        Dim surface As New Grid With {.Width = 850, .Height = 500, .Background = Brushes.AliceBlue,
                                       .HorizontalAlignment = HorizontalAlignment.Left, .VerticalAlignment = VerticalAlignment.Top}
        Dim pane = FrmMain.PanMsg
        DirectCast(pane.Parent, Panel).Children.Remove(pane)
        surface.Children.Add(pane)
        Dim param As New System.Windows.Interop.HwndSourceParameters("Pack update fixture") With {.WindowStyle = &H80000000, .Width = 1700, .Height = 1000}
        Using host As New System.Windows.Interop.HwndSource(param)
            host.RootVisual = surface
            Dim full = ReadPack("v2")
            full.Files.Clear()
            For Each count In {0, 1, 100, 1000}
                For n = full.Files.Count To count - 1
                    Dim path = "config/bulk-" & n & ".cfg"
                    File.WriteAllText(Root & path, "local")
                    full.Files.Add(New ModpackFile With {.Path = path, .Hash = New String("a"c, 40)})
                Next
                Dim batch = Await Task.Run(Function() ModpackPlan.Review(Root, full, "1.21.1 · 原版", Token, Nothing, Nothing))
                Verify(batch.Choices.Count = count, "bulk count " & count)
                Dim listRequest As New MyMsgPack.Request With {.Plan = batch, .InstanceName = "bulk"}
                MyMsgPack.ShowRequest(listRequest)
                pane.Visibility = Visibility.Visible
                Dim list = listRequest.View
                surface.UpdateLayout()
                If count > 0 Then
                    list.Items.ScrollIntoView(list.Items.Items(count - 1))
                    surface.UpdateLayout()
                    Press(list.SelectGroup)
                    list.Search.Text = "bulk-0.cfg"
                    Verify(list.Items.Items.Count = 1 AndAlso batch.Choices.All(Function(c) c.Selected), "bulk all")
                    Press(list.SkipAll)
                    Verify(Not batch.Choices.Any(Function(c) c.Selected), "bulk skip " & count)
                End If
                Press(list.Dismiss)
                Verify(listRequest.Answer.Task.IsCanceled AndAlso pane.Children.Count = 0, "closed batch")
            Next
            Mark("WPF 0 / 1 / 100 / 1000 conflicts, scrolling, filter and full-list actions OK")
            Dim request As New MyMsgPack.Request With {.Plan = again(Nothing), .InstanceName = "managed",
                .Recalculate = Function(previous, reviewToken) ModpackPlan.Review(Root, source, "1.21.1 · 原版", reviewToken, Nothing, previous)}
            Dim pending = Task.Run(Sub() MyMsgPack.Choose(request))
            For n = 1 To 60
                Await Task.Delay(15)
                MyMsgBoxTick()
                If request.View IsNot Nothing OrElse pending.IsCompleted Then Exit For
            Next
            If pending.IsCompleted Then Await pending
            Dim view = request.View
            Verify(view IsNot Nothing AndAlso pane.Children.Count = 1, "queue")
            Await Task.Delay(100)
            surface.UpdateLayout()
            Dim image As New System.Windows.Media.Imaging.RenderTargetBitmap(850, 500, 96, 96, PixelFormats.Pbgra32)
            image.Render(surface)
            Dim encoder As New System.Windows.Media.Imaging.PngBitmapEncoder()
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image))
            Using output = File.Create(Home & "pack-preview.png")
                encoder.Save(output)
            End Using
            Verify(view.Items.ActualHeight >= 40 AndAlso view.SkipWorlds.IsVisible, "default layout")
            Dim first = DirectCast(view.Items.ItemContainerGenerator.ContainerFromIndex(0), ListBoxItem)
            Dim buttons As New List(Of RadioButton)
            Dim walk As Action(Of DependencyObject) = Nothing
            walk = Sub(node)
                If TypeOf node Is RadioButton Then buttons.Add(DirectCast(node, RadioButton))
                For n = 0 To VisualTreeHelper.GetChildrenCount(node) - 1
                    walk(VisualTreeHelper.GetChild(node, n))
                Next
            End Sub
            walk(first)
            Verify(buttons.Count = 2 AndAlso buttons(0).IsChecked = True, "skip radio default")
            For Each n In {1, 0}
                buttons(n).IsChecked = True
                buttons(n).RaiseEvent(New RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent))
                Verify(request.Plan.Choices.First().Selected = (n = 1), "single choice")
            Next
            Press(view.SelectGroup)
            Verify(request.Plan.Choices.Where(Function(c) Not c.IsOptional).All(Function(c) c.Selected), "select conflicts")
            view.Search.Text = "no results"
            Press(view.SkipAll)
            Verify(Not request.Plan.Choices.Any(Function(c) c.Selected), "global skip")
            view.Search.Text = ""
            Press(view.SelectGroup)
            Press(view.Accept)
            For n = 1 To 100
                Await Task.Delay(15)
                If view.Items.IsEnabled Then Exit For
            Next
            If pending.IsCompleted Then Await pending
            Verify(view Is request.View AndAlso Not request.Plan.ChoicesChanged AndAlso request.Plan.Choices.Any(Function(c) c.Selected), "in-place recompute")
            Press(view.SkipWorlds)
            Verify(Await Task.WhenAny(pending, Task.Delay(2000)) Is pending, "dialog completion")
            Await pending
            Verify(request.BackupFolder = "" AndAlso pane.Children.Count = 0, "world skip")
            For Each cancelLoader In {False, True}
                Dim started As New TaskCompletionSource(Of Boolean)(TaskCreationOptions.RunContinuationsAsynchronously)
                Dim observed As New TaskCompletionSource(Of Boolean)(TaskCreationOptions.RunContinuationsAsynchronously)
                Dim release As New TaskCompletionSource(Of Boolean)(TaskCreationOptions.RunContinuationsAsynchronously)
                Dim slow As New MyMsgPack.Request With {.Plan = again(Nothing), .InstanceName = "cancel-review"}
                slow.Recalculate = Function(before, tok)
                    Using registration = tok.Register(Sub() observed.TrySetResult(True))
                        started.TrySetResult(True)
                        observed.Task.Wait(3000)
                        release.Task.Wait(3000)
                        tok.ThrowIfCancellationRequested()
                        Return before
                    End Using
                End Function
                Dim exited As New TaskCompletionSource(Of Boolean)(TaskCreationOptions.RunContinuationsAsynchronously)
                Dim loader As New LoaderTask(Of Integer, Integer)("cancel review",
                    Sub(worker)
                        slow.Token = worker.CreateCancellationToken()
                        Try
                            MyMsgPack.Choose(slow)
                            exited.TrySetResult(False)
                        Catch ex As Exception When TypeOf ex Is OperationCanceledException OrElse TypeOf ex Is ThreadInterruptedException
                            exited.TrySetResult(True)
                        End Try
                    End Sub)
                loader.Start(1)
                Dim waiting = exited.Task
                For n = 1 To 60
                    Await Task.Delay(15)
                    MyMsgBoxTick()
                    If slow.View IsNot Nothing Then Exit For
                Next
                Press(slow.View.SelectGroup)
                Press(slow.View.Accept)
                Try
                    Verify(Await Task.WhenAny(started.Task, Task.Delay(2000)) Is started.Task, "review started")
                    If cancelLoader Then
                        loader.Cancel()
                    Else
                        slow.View.Cancel()
                    End If
                    Verify(Await Task.WhenAny(observed.Task, Task.Delay(2000)) Is observed.Task, "cancel reached review")
                    Await Task.Delay(60)
                    Verify(Not waiting.IsCompleted AndAlso pane.Children.Count = 0, "worker waits for review outside UI")
                Finally
                    release.TrySetResult(True)
                End Try
                Verify(Await Task.WhenAny(waiting, Task.Delay(2000)) Is waiting AndAlso Await waiting, "review canceled")
                Verify(slow.Reviewing.IsCompleted, "review stopped before releasing instance")
            Next
            Using stopRequest As New CancellationTokenSource()
                Dim blocked As New MyMsgPack.Request With {.Plan = plan, .Token = stopRequest.Token}
                Dim other = Task.Run(Sub() MyMsgPack.Choose(blocked))
                Await Task.Delay(40)
                MyMsgBoxTick()
                stopRequest.Cancel()
                Try
                    Await other
                    Throw New Exception("canceled request accepted")
                Catch ex As OperationCanceledException
                End Try
                Await Task.Delay(50)
                Verify(pane.Children.Count = 0, "closed after canceled")
            End Using
        End Using
        FrmMain = previousWindow
        Mark("WPF 850x500 single preview, recheck, filtered batch skip, skip worlds, cancel OK")

        Dim normal = ModpackBackup.DefaultFolder(Root)
        Verify(Not Directory.Exists(normal), "default backup absent")
        ModpackStore.Apply(again(Nothing), Nothing, Nothing, Sub() Verify(True, ""), Token, "")
        Verify(Not Directory.Exists(normal), "skipped saves")
        ModpackStore.Restore(Root)
        Verify(ModpackManager.IsTemporaryBackupFolder(PathTemp & "TaskTemp") AndAlso
               ModpackManager.IsTemporaryBackupFolder(PathTemp & "Download\worlds") AndAlso
               ModpackManager.IsTemporaryBackupFolder(PathTemp & "Help\copies") AndAlso
               ModpackManager.IsTemporaryBackupFolder(PathTemp & "Cache\Skin") AndAlso
               ModpackManager.IsTemporaryBackupFolder(PathTemp & "Cache\Uuid\old") AndAlso
               ModpackManager.IsTemporaryBackupFolder(OsDrive & "ProgramData\PCL\TaskTemp\saved") AndAlso
               Not ModpackManager.IsTemporaryBackupFolder(PathTemp & "Downloads"), "automatic cache cleanup boundaries")
        Dim exportHost = Path.Combine(Home, "other-instance")
        Dim custom = Directory.CreateDirectory(Path.Combine(exportHost, "PCL", "data", "world-copies")).FullName
        Try
            ModpackStore.Apply(again(Nothing), Nothing, Nothing, Sub() Verify(True, ""), Token, Root & "saves")
            Throw New Exception("recursive destination")
        Catch ex As WorldBackupException
        End Try
        Using deadline As New CancellationTokenSource()
            Try
                ModpackStore.Apply(again(Nothing), Nothing, Nothing, Sub() Verify(True, ""), deadline.Token, custom,
                    Sub(stage, done, total)
                        If stage = "备份存档" Then deadline.Cancel()
                    End Sub)
                Throw New Exception("backup cancel")
            Catch ex As OperationCanceledException
            End Try
        End Using
        Verify(Not Directory.EnumerateFileSystemEntries(custom).Any() AndAlso ReadLocal("config/mod.toml") = "old", "partial snapshot")
        ModpackStore.Apply(again(Nothing), Nothing, Nothing, Sub() Verify(True, ""), Token, custom)
        Dim saved = ModpackBackup.Recent(Root)
        Verify(PathUtils.IsParentOf(custom, saved) AndAlso ModpackBackup.ContainsPrivateExportContent(custom) AndAlso
               ModpackBackup.ContainsPrivateExportContent(Path.Combine(saved, "saves/B/level.dat")), "private snapshot")
        ModpackStore.Restore(Root)
        Verify(File.Exists(Path.Combine(saved, "saves/B/level.dat")), "preserved custom backup")
        File.WriteAllText(Path.Combine(custom, "public.txt"), "keep")
        Dim exportRoot = Path.Combine(Home, "other-overrides")
        PageInstanceExport.CopyExportSettings(exportHost, exportRoot)
        Dim exportedFiles = Directory.EnumerateFiles(exportRoot, "*", SearchOption.AllDirectories).ToArray()
        Verify(exportedFiles.Length = 1 AndAlso Path.GetFileName(exportedFiles(0)) = "public.txt",
               "another instance must not export world snapshots under PCL")
        Dim aliasRoot = Home & "game\versions\alias\\"
        Dim cachePhysical = Home & "game\versions\packs\\"
        Verify(ModpackManager.IsTemporaryBackupFolder(cachePhysical & "TaskTemp\world", aliasRoot) AndAlso
               Not ModpackManager.IsTemporaryBackupFolder(cachePhysical & "TaskTemp2", aliasRoot), "cleanup under cache junction")
        Dim otherParent = Path.Combine(Home, "extra-folder-with-management")
        Dim otherPrivate = Directory.CreateDirectory(Path.Combine(otherParent, "PCL", "Modpack")).FullName
        File.WriteAllText(Path.Combine(otherPrivate, "last-world.txt"), "private")
        Verify(ModpackBackup.ContainsPrivateExportContent(otherParent) AndAlso
               ModpackBackup.ContainsPrivateExportContent(otherPrivate) AndAlso
               ModpackBackup.ContainsPrivateExportContent(Path.Combine(otherPrivate, "last-world.txt")), "foreign management directory or file")
        Dim aliasOut = Home & "aliased-export\\"
        Directory.CreateDirectory(aliasRoot & "PCL")
        Directory.CreateDirectory(aliasRoot & ".java\bin")
        File.WriteAllText(aliasRoot & "PCL\export.txt", "settings")
        File.WriteAllText(aliasRoot & ".java\bin\sample.txt", "runtime")
        PageInstanceExport.CopyExportSettings(aliasRoot, aliasOut)
        PageInstanceExport.CopyExportJava(aliasRoot, aliasRoot & ".java\\", aliasOut)
        Verify(File.ReadAllText(aliasOut & "PCL\export.txt") = "settings" AndAlso
               File.ReadAllText(aliasOut & ".java\bin\sample.txt") = "runtime", "export through game junction")
        Try
            PageInstanceExport.CopyExportJava(aliasRoot, aliasRoot & "missing\\", aliasOut)
            Throw New Exception("missing Java silently skipped")
        Catch ex As IOException
        End Try
        Mark("separate world backup, skipped, invalid path, canceled copy, custom path, restore OK")
    End Function

    Public Async Function ExerciseModpacks() As Task
        Verify(File.Exists(Home & "isolated"), "isolation")
        Dim Prior = PageInstanceLeft.Instance
        Dim StartInfo = ReadPack("v1")
        StartInfo.Associate(Root, False, Token)
        Dim Original = ReadLocal(ModpackInfo.RecordPath)
        File.WriteAllText(Root & "mods/custom.jar", "player")
        File.WriteAllText(Root & "config/user.cfg", "player")
        File.WriteAllText(Root & "config/yosbr/config/player-options.json", "player")
        File.Move(Root & "mods/off.jar", Root & "mods/off.jar.disabled")
        Dim StableTime = File.GetLastWriteTimeUtc(Root & "mods/untouched.jar")
        Dim Count = Directory.GetDirectories(Home & "game/versions").Length
        ReviewIdentity()
        Await ExerciseReview()
        Dim ConfigText = ReadLocal("PCL/config.json")
        Dim Component = New McInstallManifest.ManagedFile("mods/a.jar", StartInfo.Files.First(Function(f) f.Path = "mods/a.jar").Hash,
            File.GetLastWriteTimeUtc(Root & "mods/a.jar"), "FabricApi")
        Dim Components As New McComponents("1.21.1", New Dictionary(Of ModLoaders, String))
        Dim Record As New McInstallManifest(1, Components, DateTime.UtcNow, {Component})
        Dim CheckConfig = New McInstance(Root).Config
        Configs.McInstallManifest.Set(Record, CheckConfig)
        CheckConfig.Save()
        ModpackStore.Apply(Change("v2"), Nothing, Nothing, Sub() Verify(True, ""), Token)
        CheckConfig.DiscardCache()
        Verify(Configs.McInstallManifest.Get(CheckConfig).ManagedFiles.Count = 0, "duplicated component")
        ModpackStore.Restore(Root)
        CheckConfig.DiscardCache()
        Verify(Configs.McInstallManifest.Get(CheckConfig).RefreshModComponents(Root).ManagedFiles.Count = 1, "restored component date")
        File.WriteAllText(Root & "PCL/config.json", ConfigText)
        Mark("component ownership and timestamp restore OK")
        Dim Plan = Change("v2")
        Verify(Plan.HighRisk AndAlso Not Plan.RuntimeChanged AndAlso Not Plan.Downloads.Any(), "local plan")
        Verify(Not Plan.Target.Files.Any(Function(f) f.Path.Contains("server")), "client only")
        Verify(Plan.Current.Source Is Nothing AndAlso ModpackManager.FetchPackVersions(Nothing, Token).Count = 0, "unassociated")
        Try
            ReadPack("unsafe")
            Throw New Exception("path traversal")
        Catch ex As InvalidDataException
        End Try
        File.WriteAllText(Root & "config/mod.toml", "raced")
        Try
            ModpackStore.Apply(Plan, Nothing, Nothing, Sub() Verify(True, ""), Token)
            Throw New Exception("race")
        Catch ex As IOException
        End Try
        Verify(ReadLocal("config/mod.toml") = "raced" AndAlso ReadLocal(ModpackInfo.RecordPath) = Original, "preview race")
        File.WriteAllText(Root & "config/mod.toml", "old")
        '允许读取最后的目标文件，拒绝替换，确保确实发生部分提交后再回滚。
        Using Hold As New FileStream(Root & "shaderpacks/a.zip", FileMode.Open, FileAccess.Read, FileShare.Read)
            Try
                ModpackStore.Apply(Plan, Nothing, Nothing, Sub() Verify(True, ""), Token)
                Throw New Exception("sharing violation")
            Catch ex As IOException
            End Try
        End Using
        Verify(Not ModpackStore.InUse(Root) AndAlso ReadLocal("config/mod.toml") = "old" AndAlso Not File.Exists(Root & "mods/b.jar") AndAlso
               ReadLocal(ModpackInfo.RecordPath) = Original AndAlso ReadLocal("mods/a.jar") = "old", "rollback")
        Dim Backup = ModpackStore.Apply(Plan, Nothing, Nothing, Sub() Verify(True, ""), Token)
        Verify(ReadLocal("config/user.cfg") = "player" AndAlso ReadLocal("config/mod.toml") = "client" AndAlso
               ReadLocal("mods/extra.jar") = "custom" AndAlso ReadLocal("mods/custom.jar") = "player" AndAlso
               Not File.Exists(Root & "mods/removed.jar") AndAlso Not File.Exists(Root & "config/gone.cfg"), "ownership")
        Verify(ReadLocal("config/yosbr/options.txt") = "player" AndAlso ReadLocal("config/yosbr/config/player-options.json") = "player" AndAlso
               ReadLocal("config/yosbr/config/controlify.json") = "new" AndAlso
               ReadLocal("config/yosbr/config/sodium-options.json") = "added" AndAlso Not File.Exists(Root & "config/yosbr/config/midnightcontrols.json"), "YOSBR")
        Verify(ReadLocal("options.txt") = "key_key.forward:w" AndAlso ReadLocal("config/iris.properties") = "player" AndAlso
               ReadLocal("config/keybinds.json") = "player" AndAlso ReadLocal("shaderpacks/a.zip.txt") = "player" AndAlso
               ReadLocal("untracked.txt") = "personal" AndAlso File.GetLastWriteTimeUtc(Root & "mods/untouched.jar") = StableTime, "preferences")
        Verify(ReadLocal("resourcepacks/r.zip") = "new" AndAlso ReadLocal("shaderpacks/a.zip") = "new" AndAlso
               ReadLocal("mods/off.jar.disabled") = "new" AndAlso Not File.Exists(Root & "mods/off.jar") AndAlso
               ReadLocal("scripts/setup.zs") = "new" AndAlso ReadLocal("datapacks/world.zip") = "new", "resources")
        Verify(File.ReadAllText(Path.Combine(ModpackBackup.Recent(Root), "saves/B/level.dat")) = "level" AndAlso ReadLocal("saves/B/level.dat") = "level" AndAlso
               ReadLocal("saves/B/datapacks/b.zip") = "new" AndAlso Not Directory.Exists(Root & "saves/C"), "worlds")
        Verify(ModpackInfo.Load(Root).Version = "v2" AndAlso Count = Directory.GetDirectories(Home & "game/versions").Length, "same instance")
        Dim Marker = Directory.EnumerateFiles(Backup, "*.removed").First()
        File.Move(Marker, Marker & ".lost")
        Try
            ModpackStore.Restore(Root)
            Throw New Exception("missing removal marker not detected")
        Catch ex As IOException
        End Try
        Verify(File.Exists(Root & ModpackStore.Last) AndAlso Not File.Exists(Root & ModpackStore.Pending) AndAlso
               ModpackInfo.Load(Root).Version = "v2" AndAlso Not File.Exists(Root & "mods/removed.jar"), "restore preflight")
        File.Move(Marker & ".lost", Marker)
        ModpackStore.Restore(Root)
        Mark("missing removal marker stops restore before writes and allows retry OK")
        Verify(ReadLocal(ModpackInfo.RecordPath) = Original AndAlso ReadLocal("mods/removed.jar") = "drop", "manual restore")
        Verify(ReadLocal("config/yosbr/config/controlify.json") = "old" AndAlso ReadLocal("config/yosbr/config/midnightcontrols.json") = "old" AndAlso
               ReadLocal("config/yosbr/config/player-options.json") = "player" AndAlso ReadLocal("config/yosbr/options.txt") = "player" AndAlso
               Not File.Exists(Root & "config/yosbr/config/sodium-options.json"), "YOSBR restore")
        Mark("MR local diff, optional client layers, custom records, conflict, settings, backups, race and rollback OK")
        Dim Migration = Change("v3")
        Verify(Migration.RuntimeChanged AndAlso Migration.HighRisk, "environment warning")
        ModpackStore.Apply(Migration, Nothing, Home & "runtime", Sub() Verify(True, ""), Token)
        Verify(ReadLocal("managed.jar") = "new game" AndAlso CInt(JObject.Parse(ReadLocal("PCL/config.json"))("user")) = 1 AndAlso
               CStr(JObject.Parse(ReadLocal("PCL/config.json"))("MinecraftInstallManifest")("id")) = "new", "runtime apply")
        '模拟进程在写完部分资源后退出。尚未提交的清单、组件和配置仍在 .new 中。
        Dim Journal = JObject.Parse(ReadLocal(ModpackStore.Last))
        Dim Entries = DirectCast(Journal("Items"), JArray)
        For i = Entries.Count - 1 To Entries.Count - 4 Step -1
            Dim Dest = Root & CStr(Entries(i)("Path"))
            Dim Staged = Root & ModpackStore.Folder & "backup-" & CStr(Journal("Id")) & "/" & i
            File.Move(Dest, Staged & ".new")
            File.Copy(Staged & ".old", Dest)
        Next
        File.WriteAllText(Root & "PCL/config.json", "{""user"":2}")
        File.Move(Root & ModpackStore.Last, Root & ModpackStore.Pending)
        Verify(ModpackStore.InUse(Root) AndAlso ModpackManager.BlocksWrite(Root) AndAlso
               PathUtils.IsSame(ModpackManager.DownloadRoot(Root & "mods/a.jar"), Root), "pending write guards")
        ModpackStore.Restore(Root)
        Verify(ReadLocal("managed.jar") = "game" AndAlso ReadLocal("managed.json") = "{}" AndAlso Not ModpackStore.InUse(Root), "runtime restore")
        Verify(CInt(JObject.Parse(ReadLocal("PCL/config.json"))("user")) = 2 AndAlso
               ReadLocal("config/mod.toml") = "old" AndAlso ReadLocal(ModpackInfo.RecordPath) = Original, "partial journal")
        Mark("staged game and loader migration, partial journal recovery, untouched config OK")
        CheckThresholds()
        CheckCurseForge()
        CheckOwnership()
        PageInstanceLeft.Instance = New McInstance(Root)
        Dim Param As New System.Windows.Interop.HwndSourceParameters("Modpack fixture") With {.WindowStyle = &H80000000, .Width = 660, .Height = 400}
        Using Host As New System.Windows.Interop.HwndSource(Param)
            Dim Page = DirectCast(New PageInstanceLeft().PageGet(FormMain.PageSubType.InstanceModpack), PageInstanceModpack)
            Host.RootVisual = Page
            For i = 1 To 200
                Await Task.Delay(20)
                Page.UpdateLayout()
                If Page.PanList.ItemCount > 0 Then Exit For
            Next
            Verify(Page.LabTitle.Text.Contains("星空之旅") AndAlso Page.CardOnline.Visibility = Visibility.Collapsed AndAlso Page.LabSummary.Text.Contains("玩家新增 1 项") AndAlso Page.PanList.ItemCount > 0, "management " & Page.LabSummary.Text)
            Dim Tabs = Page.PanFilter.Children.OfType(Of MyRadioButton)().ToDictionary(Function(t) CStr(t.Tag))
            Verify(Tabs.Count = 4 AndAlso Tabs("模组").Checked AndAlso Page.LabSummary.Text = "清单 9 项，实装 9 项，玩家新增 1 项" AndAlso
                   Page.BtnCheck.Visibility = Visibility.Collapsed, "local resource counts " & Page.LabSummary.Text)
            For Each Pair In {("模组", 6), ("数据包", 2), ("资源包", 1), ("光影包", 1)}
                Dim Tab = Tabs(Pair.Item1)
                Tab.Checked = True
                Verify(Tab.Visibility = Visibility.Visible AndAlso Tab.Text = $"{If(Pair.Item1 = "模组", "Mod", Pair.Item1)} ({Pair.Item2})" AndAlso
                       Page.PanList.ItemCount = Pair.Item2, "category count " & Tab.Text)
                Dim Row = Await VisibleItem(Page)
                Dim Data = DirectCast(Row.Tag, ModpackItem)
                Verify(Row.Height = 44 AndAlso TypeOf Row.PathLogo Is MyImage AndAlso Data.Resource.Category = Pair.Item1 AndAlso
                       Row.Title = Data.Title AndAlso Row.Info.Contains(Data.Resource.FileName), "recycled row " & Tab.Text)
            Next
            Tabs("模组").Checked = True
            Page.SearchBox.Text = "EXTRA.jar"
            Verify(Page.PanList.ItemCount = 1 AndAlso Tabs("模组").Text = "Mod (1)", "search within Mods")
            Tabs("资源包").Checked = True
            Verify(Page.PanList.ItemCount = 0 AndAlso Page.LabStatus.Visibility = Visibility.Visible AndAlso
                   Page.SearchBox.Text = "EXTRA.jar" AndAlso Tabs("资源包").Text = "资源包 (0)", "filter no matches")
            Page.SearchBox.Text = ""
            Verify(Tabs("资源包").Checked AndAlso Page.PanList.ItemCount = 1 AndAlso Page.LabStatus.Visibility = Visibility.Collapsed, "clear search keeps category")
            Tabs("模组").Checked = True
            Page.SearchBox.Text = "整合包内置"
            Verify(Page.PanList.ItemCount = 5, "search displayed local source")
            Page.SearchBox.Text = "玩家新增"
            Verify(Page.PanList.ItemCount = 1, "inventory search")
            Page.SearchBox.Text = "config"
            Verify(Tabs.Values.All(Function(t) t.Text.EndsWith("(0)")), "configuration leaked into inventory")
            Mark("four categories, no configuration or shader settings, counts, search and empty state OK")
            Host.RootVisual = Nothing
        End Using
        Verify(Calls = 0, "local network")
        Await CheckAssociation()
        Await CheckCustomPackAndThirdPartyUpdate()
        CheckOptiFineDetection()
        Await CheckResourceIdentity()
        Await CheckPresentation()
        Await CheckModArtwork()
        Await CheckOnline()
        PageInstanceLeft.Instance = Prior
        Mark("managed WPF page, local source and search OK")
    End Function

    Private Async Function CheckAssociation() As Task
        Dim Previous = FrmMain, PreviousLeft = FrmInstanceLeft, PreviousPack = FrmInstanceModpack
        Dim Folder = Home & "game/versions/associate/"
        Directory.CreateDirectory(Folder & "PCL")
        File.WriteAllText(Folder & "PCL/Setup.ini", "VersionArgumentIndieV2:True" & vbCrLf)
        Dim Target As New McInstance(Folder) With {.IsLoaded = True, .Version = New McVersion("1.21.1")}
        PageInstanceLeft.Instance = Target
        FrmMain = New FormMain()
        FrmMain.PageCurrent = FormMain.PageType.InstanceSetup
        Dim Sidebar As New PageInstanceLeft With {.PageID = FormMain.PageSubType.InstanceOverall}
        FrmMain.PageLeft = Sidebar
        FrmInstanceLeft = Sidebar
        FrmMain.PanMainRight.Child = New MyPageRight With {.PageState = MyPageRight.PageStates.ContentStay}
        FrmInstanceModpack = Nothing
        Dim Overview As New PageInstanceOverall()
        Verify(Overview.PanManage.IsAncestorOf(Overview.BtnManageCheck) AndAlso
               Overview.FindName("BtnAssociate") Is Nothing, "overview BtnAssociate removed")
        Sidebar.RefreshModDisabled()
        ArchivePath = Nothing
        ModpackManager.Associate(Target)
        Verify(Sidebar.ItemModpack.Visibility = Visibility.Visible AndAlso Not ModpackManager.HasRecord(Target), "cancelled association keeps tab visible")
        ArchivePath = Home & "v1.mrpack"
        ModpackManager.Associate(Target)
        '实例设置可以重新构造同一目录的对象，关联结果仍需到达当前侧栏。
        PageInstanceLeft.Instance = New McInstance(Folder) With {.IsLoaded = True, .Version = Target.Version}
        For i = 1 To 200
            If Sidebar.PageID = FormMain.PageSubType.InstanceModpack Then Exit For
            Await Task.Delay(15)
        Next
        Verify(ModpackManager.HasRecord(Target) AndAlso Sidebar.ItemModpack.Visibility = Visibility.Visible AndAlso
               Sidebar.ItemModpack.Checked AndAlso Sidebar.PageID = FormMain.PageSubType.InstanceModpack AndAlso
               TypeOf FrmMain.PageRight Is PageInstanceModpack, "immediate association navigation")
        Dim Page = FrmInstanceModpack
        Dim Param As New System.Windows.Interop.HwndSourceParameters("Association") With {.WindowStyle = &H80000000, .Width = 660, .Height = 400}
        Using Host As New System.Windows.Interop.HwndSource(Param)
            Host.RootVisual = Page
            For i = 1 To 200
                If Page.LabSummary.Text <> "" Then Exit For
                Await Task.Delay(15)
            Next
            Dim Count = Page.PanList.ItemCount
            Directory.CreateDirectory(Folder & "mods")
            File.WriteAllText(Folder & "mods/extra.jar", "extra")
            Sidebar.Refresh_Click(Sidebar.ItemModpack.Buttons.Single(), EventArgs.Empty)
            For i = 1 To 200
                If Page.PanList.ItemCount = Count + 1 Then Exit For
                Await Task.Delay(15)
            Next
            Verify(Count > 0 AndAlso Page.PanList.ItemCount = Count + 1 AndAlso Calls = 0, "local sidebar refresh")
            File.Move(Folder & ModpackInfo.RecordPath, Folder & "previous.json")
            Sidebar.Refresh()
            For i = 1 To 200
                If Page.PanUnconverted.Visibility = Visibility.Visible Then Exit For
                Await Task.Delay(15)
            Next
            Verify(Sidebar.PageID = FormMain.PageSubType.InstanceModpack AndAlso Sidebar.ItemModpack.Checked AndAlso
                   Sidebar.ItemModpack.Visibility = Visibility.Visible AndAlso Page.PanUnconverted.Visibility = Visibility.Visible AndAlso
                   Page.PanManage.Visibility = Visibility.Collapsed, "removed record shows unconverted card")
            Host.RootVisual = Nothing
        End Using
        PageInstanceLeft.Instance = New McInstance(Home & "game/versions/other-instance") With {.IsLoaded = True, .Version = Target.Version}
        Sidebar.RefreshModDisabled()
        Sidebar.ModpackAssociated(Target)
        Verify(Sidebar.ItemModpack.Visibility = Visibility.Visible, "modpack tab always visible after instance switch")
        ArchivePath = Nothing
        FrmInstanceModpack = PreviousPack
        FrmInstanceLeft = PreviousLeft
        FrmMain = Previous
        Mark("advanced association, immediate sidebar, local refresh and instance switch OK")
    End Function

    Private Async Function CheckCustomPackAndThirdPartyUpdate() As Task
        Dim Server = Environment.GetEnvironmentVariable("BENCH_URL")
        Dim CustomRoot = Home & "game\versions\custom-pack\"
        Directory.CreateDirectory(CustomRoot & "mods")
        Directory.CreateDirectory(CustomRoot & "config")
        Directory.CreateDirectory(CustomRoot & "saves\W")
        Directory.CreateDirectory(CustomRoot & "PCL")
        File.WriteAllText(CustomRoot & "mods\a.jar", "old")
        File.WriteAllText(CustomRoot & "mods\off.jar.disabled", "disabled")
        File.WriteAllText(CustomRoot & "config\mod.toml", "old")
        File.WriteAllText(CustomRoot & "options.txt", "key_key.forward:w")
        File.WriteAllText(CustomRoot & "saves\W\level.dat", "save")
        File.WriteAllText(CustomRoot & "PCL\Setup.ini", "VersionArgumentIndieV2:True" & vbCrLf)

        '另一实例可以把备份放在此处。已有快照不能纳入自建清单，旧清单也不能删除后来被标记的副本。
        For Each folder In {"world-copy", "old-copy"}
            Dim snapshot = CustomRoot & "config\\" & folder
            Directory.CreateDirectory(snapshot & "\saves\B")
            File.WriteAllText(snapshot & "\saves\B\level.dat", "private")
        Next
        File.WriteAllText(CustomRoot & "config\world-copy\.pcl-world-backup", "")
        'R2: 玩家自建版本转换为整合包
        Dim FeedUrl = Server & "/custom-feed.json"
        Dim Created = ModpackInfo.CreateFromInstance(CustomRoot, "My Pack", "1.0.0", "1.21.1", "", "", "Alice", "Custom desc", FeedUrl, Token)
        Verify(Not Created.Files.Any(Function(f) f.Path.StartsWith("config/world-copy/")) AndAlso
               Created.Files.Any(Function(f) f.Path = "config/old-copy/saves/B/level.dat" AndAlso f.Owned), "custom pack must not adopt world backups")
        File.WriteAllText(CustomRoot & "config\old-copy\.pcl-world-backup", "")
        Verify(Created.Format = "Custom" AndAlso Created.CustomUpdateUrl = FeedUrl, "custom pack created")
        Verify(Created.Files.Any(Function(f) f.Path = "mods/a.jar" AndAlso f.Owned) AndAlso
               Created.Files.Any(Function(f) f.Path = "config/mod.toml" AndAlso f.Owned) AndAlso
               Not Created.Files.Any(Function(f) f.Path.EndsWith(".disabled")) AndAlso
               Not Created.Files.Any(Function(f) f.Path = "options.txt") AndAlso
               Not Created.Files.Any(Function(f) f.Path.StartsWith("saves/")), "custom pack file filter")
        Dim Reloaded = ModpackInfo.Load(CustomRoot)
        Verify(Reloaded IsNot Nothing AndAlso Reloaded.Format = "Custom" AndAlso Reloaded.Author = "Alice" AndAlso Reloaded.CustomUpdateUrl = FeedUrl, "custom pack reload")

        'R2+R3: Custom -> Modrinth 跨格式更新 + CustomUpdateUrl 保留与迁移
        Dim PlainV2 = ReadPack("v2")
        Dim PreservedPlan = ModpackPlan.Create(CustomRoot, PlainV2, "1.21.1 · 原版", Function(p) True, Function(p) True, Token)
        Verify(Not PreservedPlan.Rows.Any(Function(row) row.Path.Contains("old-copy")), "old manifest must not delete world backups")
        Verify(PreservedPlan.Target.CustomUpdateUrl = FeedUrl AndAlso PreservedPlan.Target.Author = "Alice", "preserve custom update url on update")

        'R3: 导出分发继承（pcl.modpack.json）
        Dim DistPath = Home & "dist-v2.mrpack"
        File.Copy(Home & "v2.mrpack", DistPath, True)
        Dim DistMeta = ModpackArchive.BuildDistributionMetadata(New ModpackInfo With {.CustomUpdateUrl = "https://example.com/v2-feed.json", .Author = "Bob", .Summary = "Inherited"})
        Verify(DistMeta IsNot Nothing AndAlso CStr(DistMeta("updateUrl")) = "https://example.com/v2-feed.json", "build dist meta")
        Using Zip = ZipFile.Open(DistPath, ZipArchiveMode.Update)
            Using Writer As New StreamWriter(Zip.CreateEntry(ModpackInfo.MetadataFileName).Open())
                Writer.Write(DistMeta.ToString(Formatting.None))
            End Using
        End Using
        Dim ImportedDist = ModpackArchive.Read(DistPath, Nothing, Nothing, Token)
        Verify(ImportedDist.CustomUpdateUrl = "https://example.com/v2-feed.json" AndAlso ImportedDist.Author = "Bob", "import inherits pcl.modpack.json")
        Dim MigratedPlan = ModpackPlan.Create(CustomRoot, ImportedDist, "1.21.1 · 原版", Function(p) True, Function(p) True, Token)
        Verify(MigratedPlan.Target.CustomUpdateUrl = "https://example.com/v2-feed.json", "update migrates custom update url")

        'R3: 协议 1（GitHub Releases 规范化 + 解析 + 自定义 JSON + 直链）
        Verify(ModpackUpdateFeed.NormalizeUrl("https://github.com/owner/repo") = "https://api.github.com/repos/owner/repo/releases", "normalize github url")
        Dim CustomFeed = Await Task.Run(Function() ModpackUpdateFeed.Fetch(FeedUrl, Token))
        Verify(CustomFeed.Kind = ModpackFeedKind.JsonManifest AndAlso CustomFeed.Releases.Count = 2 AndAlso
               CustomFeed.Releases.First().Version = "2.0.0" AndAlso CustomFeed.Releases.First().DownloadUrl = Server & "/v2.mrpack", "fetch custom json feed")
        Dim Recommended = ModpackUpdateFeed.FindRecommendedUpdate(Reloaded, CustomFeed.Releases)
        Verify(Recommended IsNot Nothing AndAlso Recommended.Version = "2.0.0", "recommend 2.0.0 over 1.0.0")
        Reloaded.Version = "2.0.0"
        Verify(ModpackUpdateFeed.FindRecommendedUpdate(Reloaded, CustomFeed.Releases) Is Nothing, "no update when already 2.0.0")

        Dim GhFeed = Await Task.Run(Function() ModpackUpdateFeed.Fetch(Server & "/gh-releases.json", Token))
        Verify(GhFeed.Kind = ModpackFeedKind.GitHubReleases AndAlso GhFeed.Releases.Count = 2 AndAlso
               GhFeed.Releases.All(Function(r) r.FileName = "pack-client.mrpack"), "github releases filters draft and server zip")
        Dim GhRec = ModpackUpdateFeed.FindRecommendedUpdate(New ModpackInfo With {.Name = "My Pack", .Version = "1.0.0", .Game = "1.21.1"}, GhFeed.Releases)
        Verify(GhRec IsNot Nothing AndAlso GhRec.Version = "v2.0.0", "github prefers stable release over prerelease")

        Dim DirectFeed = Await Task.Run(Function() ModpackUpdateFeed.Fetch(Server & "/v2.mrpack", Token))
        Verify(DirectFeed.Kind = ModpackFeedKind.DirectArchive AndAlso DirectFeed.Releases.Single().IsDirectArchive AndAlso
               DirectFeed.Releases.Single().Version = "v2" AndAlso DirectFeed.Releases.Single().PackName = "星空之旅" AndAlso
               DirectFeed.ETag = """v2.mrpack-etag""", "direct archive feed with range peek")

        'R1: GitHub blob/tag 规范化、HEAD 403 预签名回退、308 重定向与 HTML 错误页拦截
        Verify(ModpackUpdateFeed.NormalizeUrl("https://github.com/owner/repo/releases/tag/v1.2.3") = "https://api.github.com/repos/owner/repo/releases/tags/v1.2.3", "normalize github tag url")
        Verify(ModpackUpdateFeed.NormalizeUrl("https://github.com/owner/repo/blob/main/feed.json") = "https://raw.githubusercontent.com/owner/repo/main/feed.json", "normalize github blob url")
        Dim Head403Feed = Await Task.Run(Function() ModpackUpdateFeed.Fetch(Server & "/head-403/v2.mrpack", Token))
        Verify(Head403Feed.Kind = ModpackFeedKind.DirectArchive AndAlso Head403Feed.Releases.Single().Version = "v2" AndAlso
               Head403Feed.ETag = """head403-etag""", "HEAD 403 fallback with range peek")
        Dim Redir308Path = Home & "redir308.mrpack"
        Dim RedirHost = Await Task.Run(Function() ModpackArchive.Download(Server & "/redirect-308/v2.mrpack", Redir308Path, Token))
        Verify(RedirHost = "127.0.0.1" AndAlso ModpackArchive.IsZipFile(Redir308Path), "308 redirect download")
        Dim HtmlDest = Home & "html-err.zip"
        Try
            Await Task.Run(Function() ModpackArchive.Download(Server & "/html-error.zip", HtmlDest, Token))
            Throw New Exception("html error page should be rejected")
        Catch ex As InvalidDataException
        End Try
        Verify(Not File.Exists(HtmlDest), "rejected non-zip partial file deleted")

        'R2: 语义版本比较（含 Dev- 前缀、v 前缀、单数字）与 ModpackPlan 版本验证
        Verify(ModpackUpdateFeed.CompareVersion("Dev-1.0.2", "Dev-1.0.1", "1.21.1") = ModpackVersionRelation.Upgrade, "Dev-1.0.2 > Dev-1.0.1")
        Verify(ModpackUpdateFeed.CompareVersion("Dev-1.0.2", "1.0.2", "1.21.1") = ModpackVersionRelation.Downgrade, "Dev-1.0.2 < 1.0.2")
        Verify(ModpackUpdateFeed.CompareVersion("v1.0.0", "1.0.0", "1.21.1") = ModpackVersionRelation.Same, "v1.0.0 == 1.0.0")
        Verify(ModpackUpdateFeed.CompareVersion("2.0.0", "1.5.0", "1.21.1") = ModpackVersionRelation.Upgrade, "2.0.0 > 1.5.0")
        Verify(ModpackUpdateFeed.CompareVersion("v1", "v2", "1.21.1") = ModpackVersionRelation.Downgrade, "v1 < v2")
        Dim DirectRec = ModpackUpdateFeed.FindRecommendedUpdate(New ModpackInfo With {.Name = "星空之旅", .Version = "v1", .Game = "1.21.1"}, DirectFeed.Releases)
        Verify(DirectRec IsNot Nothing AndAlso DirectRec.Version = "v2", "direct feed with peeked version recommends upgrade")
        Dim UnknownDirect = New List(Of ModpackRemoteRelease) From {New ModpackRemoteRelease With {.Id = "direct", .Version = "custom-build", .IsDirectArchive = True, .ReleaseDate = DateTime.MinValue}}
        Verify(ModpackUpdateFeed.FindRecommendedUpdate(New ModpackInfo With {.Name = "星空之旅", .Version = "other-build", .Game = "1.21.1"}, UnknownDirect) Is Nothing, "unknown direct version without date not false-positive")

        Dim CheckRoot = Home & "game\versions\ver-check\"
        Directory.CreateDirectory(CheckRoot)
        ReadPack("v2").Associate(CheckRoot, True, Token)
        Dim SamePlan = ModpackPlan.Create(CheckRoot, ReadPack("v2"), "1.21.1 · 原版", Function(p) True, Function(p) True, Token)
        Verify(SamePlan.IsIdenticalArchive AndAlso SamePlan.IsNoOpSameVersion, "identical archive no-op")
        Dim DownPlan = ModpackPlan.Create(CheckRoot, ReadPack("v1"), "1.21.1 · 原版", Function(p) True, Function(p) True, Token)
        Verify(DownPlan.VersionRelation = ModpackVersionRelation.Downgrade AndAlso DownPlan.HighRisk AndAlso
               DownPlan.Risks.Any(Function(r) r.Contains("降级")), "downgrade high risk")
        Dim MismatchPlan = ModpackPlan.Create(CheckRoot, ReadPack("v2"), "1.21.1 · 原版", Function(p) True, Function(p) True, Token, expectedVersion:="9.9.9")
        Verify(MismatchPlan.HighRisk AndAlso MismatchPlan.Risks.Any(Function(r) r.Contains("不一致")), "declared version mismatch high risk")
        Directory.Delete(CheckRoot, True)

        '单对象 JSON 清单解析测试（含相对路径、sha512+sha1 双哈希匹配）
        Dim SingleJson = "{""version"":""3.0.0"",""downloadUrl"":""packs/v3.mrpack"",""notes"":""hi"",""sha512"":""" & New String("a"c, 128) & """,""sha1"":""" & New String("b"c, 40) & """}"
        Dim SingleFeed = ModpackUpdateFeed.ParseJson(SingleJson, New Uri("https://example.com/feed/latest.json"))
        Verify(SingleFeed.Releases.Single().DownloadUrl = "https://example.com/feed/packs/v3.mrpack" AndAlso
               SingleFeed.Releases.Single().Changelog = "hi" AndAlso
               SingleFeed.Releases.Single().Sha1 = New String("b"c, 40), "single object relative url and dual digest")
        Verify(ModpackUpdateFeed.FindRecommendedUpdate(New ModpackInfo With {.Name = "My Pack", .Version = "1.0.0", .Game = "1.21.1", .ArchiveHash = New String("b"c, 40)}, SingleFeed.Releases) Is Nothing,
               "sha1 match suppresses duplicate archive even when sha512 is primary")
        '仅含 server 资产的 GitHub Release 必须跳过
        Dim ServerOnlyGh = "[{""tag_name"":""v9.0.0"",""draft"":false,""prerelease"":false,""assets"":[{""name"":""pack-server.zip"",""browser_download_url"":""https://example.com/s.zip""}]}]"
        Try
            ModpackUpdateFeed.ParseJson(ServerOnlyGh, New Uri("https://api.github.com/repos/a/b/releases"))
            Throw New Exception("server-only github release should be rejected")
        Catch ex As InvalidDataException
        End Try
        '非字符串字段 pcl.modpack.json 不得中断导入
        Dim BadMetaPath = Home & "bad-meta-v2.mrpack"
        File.Copy(Home & "v2.mrpack", BadMetaPath, True)
        Using Zip = ZipFile.Open(BadMetaPath, ZipArchiveMode.Update)
            Using Writer As New StreamWriter(Zip.CreateEntry(ModpackInfo.MetadataFileName).Open())
                Writer.Write("{""updateUrl"":[""bad""],""author"":{}}")
            End Using
        End Using
        Dim BadMetaPack = ModpackArchive.Read(BadMetaPath, Nothing, Nothing, Token)
        Verify(BadMetaPack.CustomUpdateUrl Is Nothing, "non-string pcl.modpack.json ignored safely")

        'R2: 解除整合包管理仅移除记录不删文件
        ModpackInfo.Unlink(CustomRoot)
        Verify(Not File.Exists(CustomRoot & ModpackInfo.RecordPath) AndAlso File.Exists(CustomRoot & "mods\a.jar") AndAlso File.Exists(CustomRoot & "saves\W\level.dat"), "unlink preserves files")
        Mark("custom pack conversion, unlink, distribution inheritance and protocol 1 feeds OK")
    End Function

    Private Sub CheckOptiFineDetection()
        'Issue #4 回归：OptiFineHashes 内嵌表解析、时间戳变化但 SHA-1 仍匹配时保留组件、非隔离 McInstance.Load 读取清单恢复 OptiFine
        Verify(McInstallManifest.OptiFineHashCount > 100, "embedded OptiFineHashes loaded")
        Verify(McInstallManifest.ParseOptiFineOriginalName("OptiFine_1.12.2_HD_U_G5.jar", "1.12.2") = "G5", "parse OF 1.12.2 G5")
        Verify(McInstallManifest.ParseOptiFineOriginalName("preview_OptiFine_1.12.2_HD_U_G5_pre1.jar", "1.12.2") = "G5_pre1", "parse OF preview")
        Verify(McInstallManifest.ParseOptiFineOriginalName("OptiFine_1.8.0_HD_U_H5.jar", "1.8") = "H5", "parse OF 1.8.0 for 1.8")
        Verify(McInstallManifest.ParseOptiFineOriginalName("OptiFine_1.12.2_HD_U_G5.jar", "1.20.1") Is Nothing, "reject mismatched MC version")

        Dim GameRoot = Home & "optifine-non-indie\"
        Dim InstanceDir = GameRoot & "versions\1.12.2-forge-of\"
        Directory.CreateDirectory(GameRoot & "mods")
        Directory.CreateDirectory(InstanceDir & "PCL")
        Dim OfJar = GameRoot & "mods\OptiFine_1.12.2_HD_U_G5.jar"
        File.WriteAllText(OfJar, "optifine-fixture-bytes")
        Dim Sha1 = CryptographyUtils.ComputeFileHash(OfJar, CryptographyUtils.HashMethod.Sha1)
        Dim OldTime = New DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        File.SetLastWriteTimeUtc(OfJar, OldTime)
        Dim OfEntry = New JObject From {{"InstanceName", "1.12.2-OptiFine_HD_U_G5"}, {"FileName", "OptiFine_1.12.2_HD_U_G5.jar"}}
        Dim Comps = New McComponents("1.12.2", New Dictionary(Of ModLoaders, String) From {{ModLoaders.Forge, "14.23.5.2864"}}, OfEntry)
        Dim Manifest = New McInstallManifest(1, Comps, OldTime, {New McInstallManifest.ManagedFile("mods/optifine_1.12.2_hd_u_g5.jar", Sha1, OldTime, "OptiFine")})

        '时间戳变更但内容未变：保留 OptiFine 并刷新时间戳
        Dim NewTime = New DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc)
        File.SetLastWriteTimeUtc(OfJar, NewTime)
        Dim Refreshed = Manifest.RefreshModComponents(GameRoot)
        Verify(Refreshed.Components.OptiFineVersion = "HD_U_G5" AndAlso Refreshed.ManagedFiles.Count = 1 AndAlso
               Refreshed.ManagedFiles(0).LastWriteTimeUtc.ToUniversalTime() = NewTime, "RefreshModComponents preserves OF on timestamp change")

        '非隔离 McInstance.Load() 应读取清单并识别 OptiFine G5
        Dim PrevFolder = _McFolderSelected
        Try
            _McFolderSelected = GameRoot
            File.WriteAllText(InstanceDir & "1.12.2-forge-of.json",
                "{""id"":""1.12.2-forge-of"",""clientVersion"":""1.12.2"",""mainClass"":""net.minecraft.launchwrapper.Launch"",""libraries"":[{""name"":""net.minecraftforge:forge:1.12.2-14.23.5.2864""}]}")
            File.WriteAllText(InstanceDir & "PCL\Setup.ini", "VersionArgumentIndieV2:False" & vbCrLf)
            Dim Inst = New McInstance(InstanceDir)
            Configs.McInstallManifest.Set(Manifest, Inst.Config)
            Inst.Config.Save()
            Inst.Load()
            Verify(Inst.Version.HasOptiFine AndAlso Inst.Version.OptiFine = "G5" AndAlso Inst.Version.OptiFineAsMod AndAlso
                   Inst.Info.Contains("OptiFine G5"), "non-isolated McInstance.Load restores OptiFine from manifest")
        Finally
            _McFolderSelected = PrevFolder
        End Try

        '文件被独占锁定时（临时读取失败）：不得误删 OptiFineEntry
        Using LockStream = New FileStream(OfJar, FileMode.Open, FileAccess.Read, FileShare.None)
            Dim LockedCheck = Manifest.RefreshModComponents(GameRoot)
            Verify(LockedCheck.Components.OptiFineVersion = "HD_U_G5" AndAlso LockedCheck.ManagedFiles.Count = 1, "RefreshModComponents keeps OF when temporarily locked")
        End Using

        '内容变更（SHA-1 不符）：正确清理 OptiFineEntry
        File.WriteAllText(OfJar, "corrupted-bytes")
        Dim Dropped = Manifest.RefreshModComponents(GameRoot)
        Verify(Dropped.Components.OptiFineEntry Is Nothing AndAlso Dropped.ManagedFiles.Count = 0, "RefreshModComponents drops OF on SHA1 mismatch")
        Mark("Issue #4 OptiFine manifest SHA1 refresh and non-isolated load OK")
    End Sub

    Private Async Function CheckResourceIdentity() As Task
        Dim Folder = Home & "resource-identity"
        Directory.CreateDirectory(Folder & "/mods")
        Dim Info As New ModpackInfo With {.Format = "Modrinth", .Game = "1.21.1"}
        Dim Expected = New String("e"c, 40)
        Dim Declared As New ModpackFile With {.Path = "mods/example.jar", .Selected = False, .Optional = True, .Hash = Expected,
            .Origin = "Modrinth", .Project = "oldProject"}
        Info.Files.Add(Declared)
        Dim Missing = ModpackPlan.Inventory(Folder, Info, Token).Single()
        Verify(Missing.Status = "未选可选项" AndAlso Missing.ProjectId = "oldProject", "unselected original")
        File.WriteAllText(Folder & "/mods/example.jar", "player")
        File.WriteAllText(Folder & "/mods/example.jar.old", "backup")
        Dim Current = ModpackPlan.Inventory(Folder, Info, Token).Single()
        Verify(Current.Path = Declared.Path AndAlso Current.ProjectId Is Nothing AndAlso Current.Status = "本地修改", "optional replaced or backup")
        Declared.Selected = True
        Declared.Hash = Current.Sha1
        Verify(ModpackPlan.Inventory(Folder, Info, Token).Single().ProjectId = "oldProject", "prefer exact path")
        Info.Files.Add(New ModpackFile With {.Path = "mods/example.jar.old", .Hash = Expected})
        File.Delete(Folder & "/mods/example.jar")
        Dim Separate = ModpackPlan.Inventory(Folder, Info, Token)
        Verify(Separate.Count = 2 AndAlso Separate.Any(Function(i) i.Path = Declared.Path AndAlso i.Status = "缺失"), "separate disabled row")
        Info.Files.Remove(Declared)
        File.Move(Folder & "/mods/example.jar.old", Folder & "/mods/example.jar")
        Verify(ModpackPlan.Inventory(Folder, Info, Token).Single().Path = "mods/example.jar", "re-enabled mod")
        Using Locked As New FileStream(Folder & "/mods/locked.jar", FileMode.CreateNew, FileAccess.Write, FileShare.None)
            Dim WithLock = ModpackPlan.Inventory(Folder, Info, Token)
            Dim Skipped = WithLock.Single(Function(f) f.FileName = "locked.jar")
            Verify(WithLock.Count = 2 AndAlso Skipped.Status = "无法读取" AndAlso Skipped.ProjectId Is Nothing AndAlso Skipped.PlayerAdded, "single locked file")
        End Using
        Info.Files.Clear()
        Info.Files.Add(New ModpackFile With {.Path = "mods/example.jar", .Hash = New String("0"c, 128)})
        Info.Files.Add(New ModpackFile With {.Path = "shaderpacks/.cache/options.txt", .Hash = Expected})
        Info.Files.Add(New ModpackFile With {.Path = "datapacks/missing/pack.mcmeta", .Hash = Expected})
        Directory.CreateDirectory(Folder & "/resourcepacks/temp")
        File.WriteAllText(Folder & "/resourcepacks/temp/readme.txt", "settings")
        Dim Results = ModpackPlan.Inventory(Folder, Info, Token)
        Verify(Results.All(Function(i) i.Category <> "光影包" AndAlso i.Category <> "资源包") AndAlso
               Results.Single(Function(i) i.Category = "数据包").Status = "缺失" AndAlso
               Results.Single(Function(i) i.Path = "mods/example.jar").Sha1.Length = 40, "real folders and fallback hash")
        Dim CacheFile = PathTemp & "Cache\LocalMod.json"
        Verify(Path.GetFullPath(CacheFile).StartsWith(Home, StringComparison.OrdinalIgnoreCase) AndAlso Not File.Exists(CacheFile), "cache isolation")
        Dim Hash = Results.Single(Function(i) i.Path = "mods/example.jar").Sha1
        Dim Target As New McInstance(Folder) With {.Version = New McVersion("1.21.1"), .IsLoaded = True}
        Dim Key = Hash & Target.Version.VanillaName & Target.Version.ModLoaders
        Dim Logo = Environment.GetEnvironmentVariable("BENCH_URL") & "/late-icon.png"
        Dim Project As New JObject From {{"Platform", CInt(ResourcePlatforms.CurseForge)}, {"Types", CInt(ResourceTypes.Mod)}, {"LogoUrl", Logo},
            {"Id", "22"}, {"RawName", "Cached project"}, {"Slug", "buildcraft"}, {"Website", "https://www.curseforge.com/minecraft/mc-mods/buildcraft"},
            {"Description", ""}, {"LastUpdate", Date.UtcNow}, {"DownloadCount", 1}, {"Tags", New JArray()}}
        For Each TestHash In {Expected, Hash}
            Dim Cache As New JObject From {{"version", Versions.LocalModCacheVersion},
                {Key, New JObject From {{"Project", Project}, {"Version", New JObject From {{"Hash", TestHash}}}}}}
            File.WriteAllText(CacheFile, Cache.ToString())
            Dim Catalog As New ModpackCatalog
            Dim Local = Catalog.Load(Target, Info, Token).Single(Function(i) i.Resource.Path = "mods/example.jar")
            Verify(If(TestHash = Hash, Local.Title = "建筑" AndAlso Local.SubTitle = "  |  BuildCraft" AndAlso Local.RawTitle = "Cached project" AndAlso Local.WikiId = 4 AndAlso Local.LogoUrl = Logo,
                      Local.Project Is Nothing AndAlso Local.WikiId = 0 AndAlso Local.LogoUrl Is Nothing), "cache identity " & Local.Title)
            If TestHash <> Hash Then Continue For
            Verify(MyImage.CachedIcon(Logo) Is Nothing, "icon should start uncached")
            Dim Row As New MyListItem()
            Row.SetResourceIcon(Local.LogoUrl, Local.Icon)
            Dim Picture = DirectCast(Row.PathLogo, MyImage)
            For i = 1 To 200
                If Picture.ActualSource = Picture.FileSource Then Exit For
                Await Task.Delay(15)
            Next
            Verify(Picture.ActualSource = Picture.FileSource AndAlso MyImage.CachedIcon(Logo) IsNot Nothing, "cached URL without downloaded image")
        Next
        Dim Match = Info.Files.First()
        Match.Project = "fixtureId"
        Match.Origin = "Modrinth"
        Match.Hash = Hash
        Dim Imported = New ModpackCatalog().Load(Target, Info, Token).Single(Function(i) i.Resource.Path = Match.Path)
        Verify(Imported.LogoUrl = Logo AndAlso Imported.ProjectUrl = "https://modrinth.com/mod/fixtureId" AndAlso
               Imported.Platform = ResourcePlatforms.Modrinth AndAlso Imported.WikiId = 0, "cross-platform logo without changing project")
        Match.Project = "99"
        Match.Origin = "CurseForge"
        Verify(New ModpackCatalog().Load(Target, Info, Token).Single(Function(i) i.Resource.Path = Match.Path).LogoUrl Is Nothing,
               "unrelated project in same platform cache")
        Mark("optional replacement, duplicate backup, enabled/disabled, locked file, folder markers, SHA-512 and cache identity OK")
    End Function

    Private DialogButtons As String()
    Private DialogChoice As Integer
    Private OpenedUrl As String
    Public Function ResourceDialog(Detail As String, Title As String, First As String, Second As String, Third As String) As Integer
        DialogButtons = {First, Second, Third}
        Return DialogChoice
    End Function
    Public Sub OpenResource(Url As String)
        OpenedUrl = Url
    End Sub

    Private Async Function VisibleItem(Page As PageInstanceModpack) As Task(Of MyListItem)
        '搜索框和卡片布局都可能调整滚动位置，等 WPF 生成首行后再读取。
        For i = 1 To 60
            Page.UpdateLayout()
            Page.PanList.BringIntoView(New Rect(0, 0, 1, 44))
            Await Task.Delay(16)
            Page.UpdateLayout()
            Dim Row = Page.PanList.Children.OfType(Of MyListItem)().FirstOrDefault()
            If Row IsNot Nothing Then Return Row
        Next
        Throw New Exception($"虚拟列表未显示首行 {Page.SearchBox.Text}, {Page.PanList.ItemCount}, {Page.PanBack.VerticalOffset}")
    End Function

    Private Async Function CheckPresentation() As Task
        Dim Target As New McInstance(Home & "game/versions/presentation") With {
            .Logo = "D:\old\PCL\Logo.png", .IsLoaded = True, .Version = New McVersion("1.21.1")}
        PageInstanceLeft.Instance = Target
        Dim Param As New System.Windows.Interop.HwndSourceParameters("Resource details") With {.WindowStyle = &H80000000, .Width = 660, .Height = 400}
        Using Host As New System.Windows.Interop.HwndSource(Param)
            Dim Page As New PageInstanceModpack
            Host.RootVisual = Page
            For i = 1 To 200
                Await Task.Delay(20)
                If Page.PanList.ItemCount > 0 Then Exit For
            Next
            Verify(Page.ImgPack.Source = Target.PathVersion & "PCL\Logo.png" AndAlso DirectCast(Page.ImgPack, Image).Source IsNot Nothing, "overview icon")
            Dim Tabs = Page.PanFilter.Children.OfType(Of MyRadioButton)().ToDictionary(Function(t) CStr(t.Tag))
            Verify(Page.LabSummary.Text = "清单 12 项，实装 12 项，玩家新增 0 项" AndAlso Tabs("资源包").Text = "资源包 (2)", "folder counts " & Page.LabSummary.Text)
            For Each Sample In {("模组", "BuildCraft", "renamed.jar"), ("模组", "木屋", "forge.jar.disabled"),
                                ("模组", "BackupBadge", "badge.jar"), ("模组", "RootBadge", "root.jar"), ("模组", "Quartz", "case.jar"),
                                ("模组", "sapling", "quilt.jar"), ("数据包", "遗迹", "world.zip"),
                                ("资源包", "Wildflower", "local"), ("光影包", "Sky Light", "clouds.zip"), ("模组", "nothing", "nothing.jar")}
                Tabs(Sample.Item1).Checked = True
                Page.SearchBox.Text = Sample.Item2
                Verify(Page.PanList.ItemCount = 1, "title search " & Sample.Item2)
                Dim Row = Await VisibleItem(Page)
                Dim Image = DirectCast(Row.PathLogo, MyImage)
                If Sample.Item2 = "nothing" Then
                    Verify(Image.ActualSource.EndsWith("NoIcon.png"), "cleared recycled icon")
                Else
                    For i = 1 To 100
                        If Image.ActualSource = "pack.png" Then Exit For
                        Await Task.Delay(10)
                    Next
                    Verify(Image.ActualSource = "pack.png", "archive or folder icon " & Sample.Item2)
                End If
                Dim ExpectedTitle = If(Sample.Item2 = "BuildCraft", "建筑", Sample.Item2)
                Verify(Row.Title = ExpectedTitle AndAlso Row.Info.Contains(Sample.Item3), "local resource title " & Row.Title)
                If Sample.Item2 = "BuildCraft" Then
                    Verify(Row.SubTitle = "  |  BuildCraft", "local resource subtitle " & Row.SubTitle)
                    DialogChoice = 2
                    Page.ShowDetails(Row, Nothing)
                    Verify(DialogButtons.SequenceEqual({"Modrinth", "MC 百科", "关闭"}) AndAlso OpenedUrl = "https://www.mcmod.cn/class/4.html", "wiki button " & OpenedUrl)
                    DialogChoice = 1
                    Page.ShowDetails(Row, Nothing)
                    Verify(OpenedUrl = "https://modrinth.com/mod/buildcraft", "embedded project link")
                    Page.SearchBox.Text = "建筑"
                    Verify(Page.PanList.ItemCount = 1, "chinese title search")
                    Dim PrevStyle = Settings.Get(Of Integer)("ToolModLocalNameStyle")
                    Try
                        Settings.Set("ToolModLocalNameStyle", 1)
                        Page.Refresh()
                        For i = 1 To 200
                            If Page.PanList.ItemCount = 1 Then Exit For
                            Await Task.Delay(15)
                        Next
                        Dim StyleRow = Await VisibleItem(Page)
                        Verify(StyleRow.Title = "renamed" AndAlso StyleRow.SubTitle = "" AndAlso
                               StyleRow.Info.Contains("建筑 / BuildCraft"), "filename-first modpack style " & StyleRow.Title & " / " & StyleRow.Info)
                    Finally
                        Settings.Set("ToolModLocalNameStyle", PrevStyle)
                    End Try
                    Page.Refresh()
                    For i = 1 To 200
                        If Page.PanList.ItemCount = 1 Then Exit For
                        Await Task.Delay(15)
                    Next
                End If
            Next
            Verify(Calls = 0, "offline display")
            For Each Sample In {("资源包", "MR resource", "Modrinth", "https://modrinth.com/resourcepack/resource"),
                                ("光影包", "CF shader", "CurseForge", "https://www.curseforge.com/minecraft/shaders/shader")}
                Tabs(Sample.Item1).Checked = True
                Page.SearchBox.Text = "renamed.zip"
                Dim Row = Await VisibleItem(Page)
                OpenedUrl = Nothing
                DialogChoice = 1
                Page.ShowDetails(Row, Nothing)
                For i = 1 To 200
                    Await Task.Delay(20)
                    If OpenedUrl IsNot Nothing Then Exit For
                Next
                Verify(OpenedUrl = Sample.Item4 AndAlso DialogButtons.SequenceEqual({Sample.Item3, "关闭", ""}), "project only " & OpenedUrl)
                Verify(Row.Title = Sample.Item2 AndAlso DirectCast(Row.PathLogo, MyImage).Source.EndsWith("/icon.png"), "project name and icon " & Row.Title)
            Next
            Dim BeforeRefresh = Calls
            PageInstanceLeft.Instance = New McInstance(Target.PathVersion) With {.IsLoaded = True, .Version = Target.Version}
            Page.Refresh()
            For i = 1 To 200
                If Page.PanList.ItemCount = 1 Then Exit For
                Await Task.Delay(15)
            Next
            Dim Preserved = Await VisibleItem(Page)
            Verify(Preserved.Title = "CF shader" AndAlso DirectCast(Preserved.PathLogo, MyImage).Source.EndsWith("/icon.png") AndAlso
                   Calls = BeforeRefresh, "preserve manual identification during refresh")
            Dim SinglePack = ModpackInfo.Load(Target.PathVersion)
            SinglePack.Files.RemoveAll(Function(f) Not f.Path.StartsWith("saves/") AndAlso Not f.Path.StartsWith("config/"))
            Dim SingleFolder = Home & "game/versions/single"
            Directory.CreateDirectory(SingleFolder & "/PCL/Modpack")
            PageInstanceLeft.Instance = New McInstance(SingleFolder)
            For Each Expected In {1, 0}
                File.WriteAllText(SingleFolder & "/" & ModpackInfo.RecordPath, JsonConvert.SerializeObject(SinglePack))
                Page.Refresh()
                For i = 1 To 200
                    If Page.LabSummary.Text <> "" Then Exit For
                    Await Task.Delay(20)
                Next
                Verify(Page.PanList.ItemCount = Expected AndAlso Page.LabSummary.Text <> "", "switch to single or empty inventory")
                If Expected = 1 Then
                    Verify(Tabs("数据包").Checked AndAlso Tabs.Values.Where(Function(t) t.Visibility = Visibility.Visible).Count() = 1, "first available")
                Else
                    Verify(Page.PanFilter.Visibility = Visibility.Collapsed AndAlso Page.LabStatus.Visibility = Visibility.Visible, "empty inventory")
                End If
                SinglePack.Files.RemoveAll(Function(f) f.Path.StartsWith("saves/"))
            Next
            Host.RootVisual = Nothing
        End Using
        CheckModUpdatePrefix()
        Mark("overview logo, archive/folder titles, disabled, recycled icons, MR/CF project links and wiki buttons OK")
    End Function

    Private Sub CheckModUpdatePrefix()
        Dim ProjectJson As New JObject From {
            {"Platform", CInt(ResourcePlatforms.CurseForge)}, {"Types", CInt(ResourceTypes.Mod)},
            {"Id", "22"}, {"RawName", "BuildCraft"}, {"Slug", "buildcraft"},
            {"Website", "https://www.curseforge.com/minecraft/mc-mods/buildcraft"},
            {"Description", ""}, {"LastUpdate", Date.UtcNow}, {"DownloadCount", 1}, {"Tags", New JArray()}
        }
        Dim TranslatedProject As New ResourceProject(ProjectJson, RegisterInCache:=False)
        Dim MakeEntry = Function(LocalName As String, OldName As String, NewName As String, Proj As ResourceProject) As LocalResourceFile
                            Return New LocalResourceFile(Path.Combine(Home, LocalName)) With {
                                .Project = Proj,
                                .ProjectVersion = New ResourceVersion With {.FileName = OldName},
                                .UpdateFile = New ResourceVersion With {.FileName = NewName}
                            }
                        End Function
        Dim Unprefixed = MakeEntry("buildcraft-1.0.jar", "buildcraft-1.0.jar", "buildcraft-2.0.jar", TranslatedProject)
        Verify(PageInstanceResources.BuildUpdatedModFileName(Unprefixed, 0) = "【建筑】buildcraft-2.0.jar", "style 0")
        Verify(PageInstanceResources.BuildUpdatedModFileName(Unprefixed, 1) = "[建筑] buildcraft-2.0.jar", "style 1")
        Verify(PageInstanceResources.BuildUpdatedModFileName(Unprefixed, 2) = "建筑-buildcraft-2.0.jar", "style 2")
        Verify(PageInstanceResources.BuildUpdatedModFileName(Unprefixed, 3) = "buildcraft-2.0-建筑.jar", "style 3")
        Verify(PageInstanceResources.BuildUpdatedModFileName(Unprefixed, 4) = "buildcraft-2.0.jar", "style 4")
        Dim Disabled = MakeEntry("buildcraft-1.0.jar.disabled", "buildcraft-1.0.jar", "buildcraft-2.0.jar", TranslatedProject)
        Verify(PageInstanceResources.BuildUpdatedModFileName(Disabled, 1) = "[建筑] buildcraft-2.0.jar.disabled", "disabled style 1")
        Verify(PageInstanceResources.BuildUpdatedModFileName(Disabled, 3) = "buildcraft-2.0-建筑.jar.disabled", "disabled style 3")
        Dim SwitchFrom0 = MakeEntry("【建筑】buildcraft-1.0.jar", "buildcraft-1.0.jar", "buildcraft-2.0.jar", TranslatedProject)
        Verify(PageInstanceResources.BuildUpdatedModFileName(SwitchFrom0, 1) = "[建筑] buildcraft-2.0.jar", "switch 0 -> 1")
        Dim SwitchFrom3 = MakeEntry("buildcraft-1.0-建筑.jar", "buildcraft-1.0.jar", "buildcraft-2.0.jar", TranslatedProject)
        Verify(PageInstanceResources.BuildUpdatedModFileName(SwitchFrom3, 1) = "[建筑] buildcraft-2.0.jar", "switch 3 -> 1")
        Dim SwitchFromLegacy3 = MakeEntry("buildcraft-1.0.jar-建筑.jar", "buildcraft-1.0.jar", "buildcraft-2.0.jar", TranslatedProject)
        Verify(PageInstanceResources.BuildUpdatedModFileName(SwitchFromLegacy3, 1) = "[建筑] buildcraft-2.0.jar", "switch legacy 3 -> 1")
        Verify(PageInstanceResources.BuildUpdatedModFileName(SwitchFromLegacy3, 3) = "buildcraft-2.0-建筑.jar", "normalize legacy 3 -> 3")
        Dim SwitchFromLegacy3Case = MakeEntry("buildcraft-1.0.jar-建筑.JAR", "buildcraft-1.0.jar", "buildcraft-2.0.jar", TranslatedProject)
        Verify(PageInstanceResources.BuildUpdatedModFileName(SwitchFromLegacy3Case, 1) = "[建筑] buildcraft-2.0.jar", "switch legacy 3 mixed case")
        Dim Already1 = MakeEntry("[建筑] buildcraft-1.0.jar", "buildcraft-1.0.jar", "buildcraft-2.0.jar", TranslatedProject)
        Verify(PageInstanceResources.BuildUpdatedModFileName(Already1, 1) = "[建筑] buildcraft-2.0.jar", "already style 1")
        Verify(PageInstanceResources.BuildUpdatedModFileName(Already1, 4) = "buildcraft-2.0.jar", "style 4 outputs clean remote name")
        Dim Already1Tilde = MakeEntry("[建筑] buildcraft~1.0.jar", "buildcraft~1.0.jar", "buildcraft~2.0.jar", TranslatedProject)
        Verify(PageInstanceResources.BuildUpdatedModFileName(Already1Tilde, 1) = "[建筑] buildcraft-2.0.jar", "already style 1 tilde sanitization")
        Dim EmptyAfterStrip = MakeEntry("[建筑] .jar", "buildcraft-1.0.jar", "buildcraft-2.0.jar", TranslatedProject)
        Verify(PageInstanceResources.BuildUpdatedModFileName(EmptyAfterStrip, 1) = "[建筑] buildcraft-2.0.jar", "empty stem after strip uses remote name")
        Dim IcJson As New JObject From {
            {"Platform", CInt(ResourcePlatforms.CurseForge)}, {"Types", CInt(ResourceTypes.Mod)},
            {"Id", "23"}, {"RawName", "Industrial Craft 2"}, {"Slug", "industrial-craft"},
            {"Website", "https://www.curseforge.com/minecraft/mc-mods/industrial-craft"},
            {"Description", ""}, {"LastUpdate", Date.UtcNow}, {"DownloadCount", 1}, {"Tags", New JArray()}
        }
        Dim IcProject As New ResourceProject(IcJson, RegisterInCache:=False)
        Dim ShortDiff = MakeEntry("[工业时代2] ic-2.jar", "ic-2.jar", "ic-3.jar", IcProject)
        Verify(PageInstanceResources.BuildUpdatedModFileName(ShortDiff, 1) = "[工业时代2] ic-3.jar", "short diff must not corrupt chinese prefix")
        Dim OldExtDiff = MakeEntry("mod-old.jar.old", "mod-old.jar", "mod-new.jar", Nothing)
        Verify(PageInstanceResources.BuildUpdatedModFileName(OldExtDiff, 4) = "mod-new.jar.old", "diff must not corrupt .old suffix")
        Dim Untranslated = MakeEntry("bench-1.0.jar", "bench-1.0.jar", "bench-2.0.jar", Nothing)
        Verify(PageInstanceResources.BuildUpdatedModFileName(Untranslated, 1) = "bench-2.0.jar", "untranslated fallback")
        Dim Tilde = MakeEntry("buildcraft~1.0.jar", "buildcraft~1.0.jar", "buildcraft~2.0.jar", TranslatedProject)
        Verify(Not PageInstanceResources.BuildUpdatedModFileName(Tilde, 1).Contains("~"), "tilde sanitization")
        Dim StaleVersion = MakeEntry("obe+1.21.1-neoforge-1.2.9.jar", "obe+1.21.1-neoforge-1.2.16-patch.1.jar", "obe+1.21.1-neoforge-2.0.0-beta.7.jar", Nothing)
        Verify(PageInstanceResources.BuildUpdatedModFileName(StaleVersion, 1) = "obe+1.21.1-neoforge-2.0.0-beta.7.jar", "stale local filename self-heals")
        Dim CrossPlatformSep = MakeEntry("certain-1.2.1-mc1.21.1.jar", "certain-1.2.1+mc1.21.1.jar", "certain-1.2.2+mc1.21.1.jar", Nothing)
        Verify(PageInstanceResources.BuildUpdatedModFileName(CrossPlatformSep, 1) = "certain-1.2.2+mc1.21.1.jar", "cross-platform separator mismatch")
        Dim McVerCollision = MakeEntry("VanillaBackport-neoforge-1.21.1-1.2.jar", "VanillaBackport-neoforge-1.21.1-1.2.jar", "VanillaBackport-neoforge-1.21.1-1.2.2.jar", Nothing)
        Verify(PageInstanceResources.BuildUpdatedModFileName(McVerCollision, 4) = "VanillaBackport-neoforge-1.21.1-1.2.2.jar", "short diff must not corrupt mc version")
        Dim RenamedWiki = MakeEntry("[旧中文名] buildcraft-1.0.jar", "buildcraft-1.0.jar", "buildcraft-2.0.jar", TranslatedProject)
        Verify(PageInstanceResources.BuildUpdatedModFileName(RenamedWiki, 1) = "[建筑] buildcraft-2.0.jar", "wiki rename must not double prefix")
        Dim UnprefixedTilde = MakeEntry("buildcraft~1.0.jar", "buildcraft~1.0.jar", "buildcraft~2.0.jar", Nothing)
        Verify(PageInstanceResources.BuildUpdatedModFileName(UnprefixedTilde, 4) = "buildcraft-2.0.jar", "style 4 tilde sanitization")
        Verify(PageInstanceResources.BuildUpdatedModFileName(UnprefixedTilde, 1) = "buildcraft-2.0.jar", "untranslated tilde sanitization")
        Dim ListRow As New MyListItem With {.Height = 44}
        ListRow.Measure(New Size(200, 44))
        ListRow.Arrange(New Rect(0, 0, 200, 44))
        ListRow.UpdateLayout()
        Verify(ListRow.PanTitle.Margin.Left = 4 AndAlso ListRow.LabTitle.Margin.Left = 0, "MyListItem single left margin")
        Mark("mod update prefix rules (0-4, disabled, style switch, legacy suffix, fallback, tilde, short diff, margin) OK")
    End Sub

    Private Sub CheckCurseForge()
        Dim Folder = Home & "game/versions/cf"
        Dim Resolve As Func(Of Integer(), JArray) = Function(ids) JArray.Parse(File.ReadAllText(Home & "files.json"))
        Dim Info = ModpackArchive.Read(Home & "old.zip", Resolve,
            New ModpackSource With {.Project = "22", .Release = "9", .Platform = "CurseForge"}, Token)
        Info.Associate(Folder, False, Token)
        File.Move(Folder & "/mods/test-0.jar", Folder & "/mods/test-0.jar.disabled")
        Dim Update = ModpackArchive.Read(Home & "new.zip", Resolve, Nothing, Token)
        Dim Plan = ModpackPlan.Create(Folder, Update, Info.EnvironmentName, Function(p) True, Function(p) False, Token)
        Verify(Plan.Downloads.Single().Path = "mods/test-1.jar" AndAlso Plan.Current.Source.Verified, "CF download")
        Dim Downloads As New Dictionary(Of String, String) From {{"mods/test-1.jar", Home & "download.jar"}}
        ModpackStore.Apply(Plan, Downloads, Nothing, Sub() Verify(True, ""), Token)
        Verify(ModpackInfo.Load(Folder).Source Is Nothing AndAlso Not File.Exists(Folder & "/mods/test-0.jar.disabled") AndAlso
               File.ReadAllText(Folder & "/mods/test-1.jar.disabled") = "new", "CF disabled rename")
        Try
            ModpackArchive.Read(Home & "new.zip", Function(ids) New JArray(), Nothing, Token)
            Throw New Exception("missing CF dependency")
        Catch ex As InvalidDataException
        End Try
        Mark("CF file IDs, disabled move, missing response, local source transition OK")
    End Sub

    Private Sub CheckThresholds()
        Dim Folder = Directory.CreateDirectory(Home & "risk").FullName
        For Each Values In {(100, 14, 0, False), (100, 15, 0, True), (100, 0, 15, True), (100, 10, 10, True), (10, 3, 0, True)}
            Dim Old As New ModpackInfo With {.Format = "Modrinth", .Game = "1.21.1"}
            Dim Target As New ModpackInfo With {.Format = Old.Format, .Game = Old.Game}
            For Each Group In {("mods/", Values.Item2), ("config/", Values.Item3)}
                For i = 1 To Values.Item1
                    Dim Name = Group.Item1 & i
                    Old.Files.Add(New ModpackFile With {.Path = Name, .Hash = New String("0"c, 40)})
                    Target.Files.Add(New ModpackFile With {.Path = Name, .Hash = New String(If(i <= Group.Item2, "1"c, "0"c), 40)})
                Next
            Next
            Old.Associate(Folder, True, Token)
            Dim Plan = ModpackPlan.Create(Folder, Target, Old.EnvironmentName, Function(p) True, Function(p) True, Token)
            Verify(Plan.HighRisk = Values.Item4, "warning " & Values.ToString())
        Next
        Mark("risk boundaries 14/15, 15 configs, 20 mixed, 3/10 OK")
    End Sub
    Private Async Function CheckModArtwork() As Task
        '本地原包有明确的 Mod 项目号，首批资料失败时下一批仍应补齐。不能因此查整合包版本。
        Dim Folder = Home & "game/versions/artwork/"
        Directory.CreateDirectory(Folder & "PCL/Modpack")
        Dim Info As New ModpackInfo With {.Name = "Artwork", .Format = "Modrinth", .Game = "1.21.1"}
        For i = 0 To 50
            Info.Files.Add(New ModpackFile With {.Path = $"mods/mod{i}.jar", .Hash = New String("a"c, 40),
                .Origin = "Modrinth", .Project = If(i < 50, "unavailable" & i, "fixtureMod")})
        Next
        File.WriteAllText(Folder & ModpackInfo.RecordPath, JsonConvert.SerializeObject(Info))
        PageInstanceLeft.Instance = New McInstance(Folder) With {.Version = New McVersion("1.21.1"), .IsLoaded = True}
        Dim Before = Calls
        Dim Param As New System.Windows.Interop.HwndSourceParameters("Artwork") With {.WindowStyle = &H80000000, .Width = 660, .Height = 400}
        Using Host As New System.Windows.Interop.HwndSource(Param)
            Dim Page As New PageInstanceModpack()
            Host.RootVisual = Page
            For Pass = 1 To 2
                If Pass = 2 Then Page.Refresh()
                For i = 1 To 200
                    If Page.LabSummary.Text <> "" Then Exit For
                    Await Task.Delay(15)
                Next
                Page.SearchBox.Text = "Mock Project"
                For i = 1 To 200
                    Await Task.Delay(15)
                    If Page.PanList.ItemCount = 1 Then Exit For
                Next
                Verify(Page.PanList.ItemCount = 1 AndAlso Page.CardOnline.Visibility = Visibility.Collapsed AndAlso
                       Calls = Before + Pass * 2, "project batches without version checks " & (Calls - Before))
                Dim Row = Await VisibleItem(Page)
                Dim Icon = DirectCast(Row.PathLogo, MyImage)
                Verify(Row.Title = "Mock Project" AndAlso Icon.Source.EndsWith("/icon.png") AndAlso
                       DirectCast(Row.Tag, ModpackItem).ProjectUrl = "https://modrinth.com/mod/fixture", "manifest project artwork")
            Next
            Host.RootVisual = Nothing
        End Using
        Mark("uncached Mod icon, cross-platform identity, failed batch and local manifest refresh OK")
    End Function

    Private Async Function CheckOnline() As Task
        Dim Origin As New ModpackSource With {.Platform = "Modrinth", .Project = "testpack", .Release = "mr1"}
        Dim Server = Environment.GetEnvironmentVariable("BENCH_URL")
        Dim HostName = Await Task.Run(Function() ModpackArchive.Download(Server & "/v2.mrpack?token=sample", Home & "direct.mrpack", Token))
        Verify(HostName = "127.0.0.1" AndAlso ReadPack("direct").ArchiveHash = ReadPack("v2").ArchiveHash, "direct URL")
        Dim Releases = Await Task.Run(Function() ModpackManager.FetchPackVersions(Origin, Token))
        Verify(Releases.Count = 2 AndAlso Releases.First().FileName = "v2.mrpack", "MR releases")
        Dim CF As New ModpackSource With {.Platform = "CurseForge", .Project = "22", .Release = "9"}
        Dim Other = Await Task.Run(Function() ModpackManager.FetchPackVersions(CF, Token))
        Verify(Other.Single().Id = "12345", "CF releases")
        Dim PreviousWindow = FrmMain
        FrmMain = New FormMain()
        FrmMain.PageCurrent = FormMain.PageType.InstanceSetup
        File.WriteAllText(Root & "managed.json", "{""clientVersion"":""1.21.1"",""mainClass"":""fake"",""libraries"":[]}")
        File.WriteAllText(Root & "PCL/config.json", "{}")
        Dim Instance As New McInstance(Root)
        PageInstanceLeft.Instance = Instance
        Dim Old = ReadPack("v1")
        Dim Texture = Old.Files.First(Function(f) f.Path = "resourcepacks/r.zip")
        Texture.Project = "resource"
        Texture.Origin = "Modrinth"
        Texture.Release = "v1"
        Old.Source = Origin
        Old.Associate(Root, True, Token)
        Dim Param As New System.Windows.Interop.HwndSourceParameters("Online fixture") With {.WindowStyle = &H80000000, .Width = 660, .Height = 400}
        Using Host As New System.Windows.Interop.HwndSource(Param)
            Dim Page As New PageInstanceModpack
            Host.RootVisual = Page
            For i = 1 To 200
                Await Task.Delay(20)
                If Page.ComboVersion.Items.Count = 2 Then Exit For
            Next
            Verify(Page.CardOnline.Visibility = Visibility.Visible AndAlso Page.ComboVersion.SelectedIndex = 0 AndAlso
                   Page.LabCheck.Text.Contains("v2"), "online page " & Page.LabCheck.Text)
            For i = 1 To 200
                If Page.PanList.ItemCount > 0 Then Exit For
                Await Task.Delay(20)
            Next
            Page.PanFilter.Children.OfType(Of MyRadioButton)().First(Function(b) CStr(b.Tag) = "资源包").Checked = True
            Page.SearchBox.Text = "MR resource"
            For i = 1 To 200
                If Page.PanList.ItemCount = 1 Then Exit For
                Await Task.Delay(20)
            Next
            Verify(Page.PanList.ItemCount = 1, "background project metadata")
            Dim CallsBefore = Calls
            Page.PanFilter.Children.OfType(Of MyRadioButton)().First(Function(b) CStr(b.Tag) = "模组").Checked = True
            Page.PanFilter.Children.OfType(Of MyRadioButton)().First(Function(b) CStr(b.Tag) = "资源包").Checked = True
            Page.SearchBox.Text = "r.zip"
            Verify(Page.PanList.ItemCount = 1 AndAlso Page.BtnCheck.Visibility = Visibility.Visible AndAlso
                   Page.ComboVersion.SelectedIndex = 0 AndAlso Calls = CallsBefore, "filter keeps online selection without refresh")
            Host.RootVisual = Nothing
        End Using
        For Each Answer In {2, 1}
            WarningAnswer = Answer
            Dim Target As New ModpackSource With {.Platform = "Modrinth", .Project = "testpack", .Release = "mr2"}
            ModpackManager.Start(Instance, Nothing, Target, Releases.First())
            For i = 1 To 500
                Await Task.Delay(20)
                If Not McInstanceLock.IsLocked(Instance) AndAlso Not ModpackManager.IsManaging(Instance.PathVersion) Then Exit For
            Next
            Verify(Not McInstanceLock.IsLocked(Instance) AndAlso WarningCount = 3 - Answer, "worker prompt " & Answer & " / " & WarningCount)
            Verify(ModpackInfo.Load(Root).Source.Release = If(Answer = 2, "mr1", "mr2") AndAlso
                   File.Exists(Root & "mods/removed.jar") = (Answer = 2), "online release after warning")
        Next
        '下载整合包时仅清理任务缓存。目标冲突时保留玩家已有文件，并验证正常的下载、交接和安装。
        Dim Existing = Home & "game\versions\already-here\"
        Directory.CreateDirectory(Existing)
        File.WriteAllText(Existing & "player.zip", "keep")
        Dim Refused = Await PageDownloadResourceDetail.StartPackDownload(Releases.Last(), Origin, "already-here", Nothing, "online-existing")
        Dim Submitted = Await PageDownloadResourceDetail.StartPackDownload(Releases.Last(), Origin, "fresh-online", Nothing, "online-new")
        Dim Installed = Home & "game\versions\fresh-online\"
        For i = 1 To 500
            If Refused.State <> LoadState.Loading AndAlso Submitted.State <> LoadState.Loading AndAlso
                File.Exists(Path.Combine(Installed, ModpackInfo.RecordPath)) Then Exit For
            Await Task.Delay(20)
        Next
        Await Task.Delay(1150)
        Verify(Refused.State = LoadState.Failed AndAlso File.ReadAllText(Existing & "player.zip") = "keep" AndAlso
               Directory.EnumerateFiles(Existing).Count() = 1, "online install conflict")
        Verify(Submitted.State = LoadState.Finished AndAlso ModpackInfo.Load(Installed)?.Source?.Release = "mr1" AndAlso
               Not File.Exists(Installed & "原始整合包.mrpack"), "staged online install " & Submitted.State & " " & Submitted.Error?.Message)
        Verify(Submitted.PackStatus.FinalPublished AndAlso Submitted.PackStatus.Current.Finished > 0 AndAlso
               Not LoaderTaskbar.Any(Function(l) l.Name.EndsWith("fresh-online ")), "one tracked install")
        Dim reserved = ModpackManager.ReserveInstallation(Home & "game/versions/reserved")
        Verify(reserved IsNot Nothing, "reserve")
        Try
            Dim busy = Await PageDownloadResourceDetail.StartPackDownload(Releases.Last(), Origin, "reserved", Nothing, "reserved")
            For n = 1 To 250
                If busy.PackStatus.FinalPublished Then Exit For
                Await Task.Delay(20)
            Next
            Verify(busy.State <> LoadState.Finished AndAlso busy.PackStatus.FinalPublished AndAlso Not busy.PackStatus.Pending, "reserved target settled")
        Finally
            reserved()
        End Try
        Mark("online installation staging and same-name player file preserved OK")
        Await CheckInitialInstall()
        FrmMain = PreviousWindow
        Mark("MR/CF mock version lists, online WPF selection, actual worker download, cancel warning and update OK")
    End Function

    Friend Function Client(Version As String, Folder As String) As List(Of LoaderBase)
        Return New List(Of LoaderBase) From {New LoaderTask(Of Integer, Integer)("client",
            Sub()
                Directory.CreateDirectory(Folder)
                Dim Name = New DirectoryInfo(Folder).Name
                Dim Profile As New JObject From {{"id", Name}, {"mainClass", "test"}, {"clientVersion", Version}, {"libraries", New JArray()}}
                File.WriteAllText(Folder & Name & ".json", Profile.ToString())
                Using Jar = ZipFile.Open(Folder & Name & ".jar", ZipArchiveMode.Create)
                    Using Entry As New StreamWriter(Jar.CreateEntry("version.json").Open())
                        Entry.Write(New JObject From {{"id", Version}}.ToString())
                    End Using
                End Using
            End Sub)}
    End Function

    Friend Function Fabric(Version As String, Game As String, Folder As String) As List(Of LoaderBase)
        Return New List(Of LoaderBase) From {New LoaderTask(Of Integer, Integer)("fabric",
            Sub()
                Dim Name = $"fabric-loader-{Version}-{Game}"
                Dim Location = Directory.CreateDirectory(Folder & "versions\" & Name)
                Dim Libraries As New JArray(New JObject From {{"name", "net.fabricmc:fabric-loader:" & Version}})
                File.WriteAllText(Path.Combine(Location.FullName, Name & ".json"), New JObject From {{"libraries", Libraries}}.ToString())
            End Sub)}
    End Function

    Private Async Function CheckInitialInstall() As Task
        Dim CF As New ModpackSource With {.Platform = "CurseForge", .Project = "99", .Release = "203"}
        For Each Bundle In {("cf-install.zip", "fresh-cf", CF), ("modpack.mrpack", "fresh-mr", CType(Nothing, ModpackSource))}
            Dim Entry = Bundle
            Await Task.Run(Sub()
                Dim Job = ModpackInstall(Home & Entry.Item1, Entry.Item2, Source:=Entry.Item3)
                Do While Job.State = LoadState.Loading
                    Thread.Sleep(20)
                Loop
                If Job.State <> LoadState.Finished Then Throw New Exception("first install " & Job.State, Job.Error)
            End Sub)
            Dim Record = ModpackInfo.Load(Home & "game\versions\" & Entry.Item2)
            Verify(Record IsNot Nothing AndAlso Record.Files.Any(Function(f) f.Owned) AndAlso
                   File.Exists(Home & Entry.Item1) AndAlso Record.Source?.Project = Entry.Item3?.Project, "install record " & Entry.Item2)
        Next
        Mark("CF and MR installer records and retention of local archive OK")
        Dim Fresh As New McInstance(Home & "game\versions\fresh-mr")
        PageInstanceLeft.Instance = Fresh
        Settings.Set("VersionArgumentJavaV2", 3, Fresh)
        Fresh.Config.Set("InstanceForcedJava", New Java(Home & "fake-java", New Version(8, 0)), False)
        Fresh.Config.Save()
        ModpackManager.Start(Fresh, Home & "v3.mrpack")
        For i = 1 To 750
            Await Task.Delay(20)
            If Not McInstanceLock.IsLocked(Fresh) Then Exit For
        Next
        Verify(ModpackInfo.Load(Fresh.PathVersion).Version = "v1" AndAlso
               LoaderTaskbar.Any(Function(l) l.Name.EndsWith("fresh-mr") AndAlso l.State = LoadState.Failed AndAlso l.Error.GetDisplay(True).Contains("Java")), "Java mismatch")
        Settings.Set("VersionArgumentJavaV2", 0, Fresh)
        Mark("explicit incompatible Java stopped before commit OK")
        ModpackManager.Start(Fresh, Home & "v3.mrpack")
        For i = 1 To 750
            Await Task.Delay(20)
            If Not McInstanceLock.IsLocked(Fresh) Then Exit For
        Next
        Dim Result = New McInstance(Fresh.PathVersion).Load()
        Verify(Result.Version.VanillaName = "1.21.4" AndAlso Result.Version.ModLoaderVersions(ModLoaders.Fabric) = "0.16.14" AndAlso
               Configs.McInstallManifest.Get(Result.Config).Components.MinecraftVersion = "1.21.4", "merged runtime and component record")
        Dim Exported = Home & "export-check"
        PageInstanceExport.CopyExportSettings(Fresh.PathVersion, Path.Combine(Exported, "overrides"))
        Using Sample = ZipFile.OpenRead(Home & "v3.mrpack")
            Sample.GetEntry("modrinth.index.json").ExtractToFile(Path.Combine(Exported, "modrinth.index.json"))
        End Using
        ZipFile.CreateFromDirectory(Exported, Home & "exported.mrpack")
        Using Bundle = ZipFile.OpenRead(Home & "exported.mrpack")
            Verify(Not Bundle.Entries.Any(Function(f) f.FullName.Contains("Modpack")) AndAlso
                   Bundle.Entries.Any(Function(f) f.Name = "Setup.ini"), "private export data")
        End Using
        Verify(ReadPack("exported").Game = "1.21.4", "read exported data")
        Mark("export settings archive excludes management data and backups OK")
        ModpackStore.Restore(Fresh.PathVersion)
        Dim Previous = New McInstance(Fresh.PathVersion).Load()
        Verify(Previous.Version.VanillaName = "1.21.1" AndAlso Previous.Version.ModLoaderVersions.Count = 0, "old game")
        Mark("initial installation -> in-place MC + Fabric merge -> reload -> restore OK")
    End Function

    Private Sub CheckOwnership()
        Dim Folder = Home & "game\versions\origin\"
        ReadPack("source").Associate(Folder, False, Token)
        Dim Renamed = ReadPack("renamed")
        Dim Migrate = Function() ModpackPlan.Create(Folder, Renamed, "1.21.1 · 原版", Function(p) True, Function(p) True, Token)
        Dim Remote = Migrate()
        Verify(Remote.IdentifyDownloads(New Dictionary(Of String, String) From {{"mods/sky-2.jar", Home & "few.jar"}}, Token) AndAlso
               Migrate().Risks.Any(Function(r) r.Contains("不同的模组")), "renamed ID mismatch")
        Dim Multi = Home & "game/versions/multi/"
        ReadPack("duplicate").Associate(Multi, False, Token)
        Dim Reduced = ModpackPlan.Create(Multi, ReadPack("one-id"), "1.21.1 · 原版", Function(p) True, Function(p) True, Token)
        Verify(Reduced.Risks.Any(Function(r) r.Contains("不同的模组")), "removed secondary mod ID")
        Mark("renamed remote project changed ID, removed second ID warning OK")
        Dim Replacement = ModpackPlan.Create(Folder, ReadPack("same-path"), "1.21.1 · 原版", Function(p) True, Function(p) True, Token)
        Verify(Replacement.Risks.Any(Function(v) v.Contains("不同的模组")), "same path mod ID change")
        Dim Existing = Folder & "mods/beta.jar"
        Using Jar = ZipFile.Open(Existing, ZipArchiveMode.Create)
            Using DataWriter As New StreamWriter(Jar.CreateEntry("fabric.mod.json").Open())
                DataWriter.Write("{""id"":""beta"",""version"":""1""}")
            End Using
        End Using
        Try
            Dim Duplicate = ModpackPlan.Create(Folder, ReadPack("duplicate"), "1.21.1 · 原版", Function(p) True, Function(p) False, Token)
            ModpackStore.Apply(Duplicate, Nothing, Nothing, Sub() Verify(True, ""), Token)
            Throw New Exception("secondary id conflict")
        Catch ex As IOException When ex.Message.Contains("beta")
        End Try
        File.Delete(Existing)
        Mark("different mod ID warning and secondary Forge mod ID collision OK")
        File.Move(Folder & "mods/sky-1.jar", Folder & "mods/sky-1.jar.disabled")
        Dim Build = Function() ModpackPlan.Create(Folder, ReadPack("target"), "1.21.1 · 原版", Function(p) True, Function(p) False, Token)
        Dim Plan = Build()
        Dim Files As New Dictionary(Of String, String) From {{"resourcepacks/pack-v1.zip", Home & "tex"}}
        ModpackStore.Apply(Plan, Files, Nothing, Sub() Verify(True, ""), Token)
        Verify(File.Exists(Folder & "mods/sky-2.jar.disabled") AndAlso Not File.Exists(Folder & "mods/sky-1.jar.disabled") AndAlso
               File.ReadAllText(Folder & "resourcepacks/pack-v1.zip") = "second", "source transition and ZIP name")
        ModpackStore.Restore(Folder)
        Dim Count As Integer
        Try
            ModpackStore.Apply(Build(), Files, Nothing, Sub()
                Count += 1
                If Count <> 2 Then Return
                Using Bundle = ZipFile.OpenRead(Home & "target.mrpack")
                    Bundle.GetEntry("overrides/mods/sky-2.jar").ExtractToFile(Folder & "mods/sky-2.jar.disabled")
                End Using
            End Sub, Token)
            Throw New Exception("concurrent addition")
        Catch ex As IOException
        End Try
        Verify(File.Exists(Folder & "mods/sky-2.jar.disabled") AndAlso File.Exists(Folder & "mods/sky-1.jar.disabled") AndAlso
               Not ModpackStore.InUse(Folder), "rollback must skip unapplied identical file")
        File.Delete(Folder & "mods/sky-1.jar.disabled")
        Verify(Build().Rows.Any(Function(r) r.Status.Contains("玩家更新")), "reuse upgraded file")
        Dim Before = ModpackStore.Apply(Build(), Files, Nothing, Sub() Verify(True, ""), Token)
        Dim After = ModpackStore.Apply(Build(), Files, Nothing, Sub() Verify(True, ""), Token)
        Verify(Not Directory.Exists(Before) AndAlso File.Exists(Path.Combine(After, "files.json")), "backup retention")
        Mark("last backup and file index OK")
        Dim Moved = Build()
        Directory.Move(Folder, Home & "renamed")
        Try
            ModpackStore.Apply(Moved, Files, Nothing, Sub() Verify(True, ""), Token)
            Throw New Exception("missing folder")
        Catch ex As IOException
        End Try
        Verify(Not Directory.Exists(Folder), "renamed instance recreated")
        Dim Data As New JObject From {{"fileName", "bundle.zip"}, {"modules", New JArray(New JObject From {{"name", "pack.mcmeta"}}, New JObject From {{"name", "data"}})}}
        Verify(ModpackArchive.CurseFolder(Data) = "datapacks", "CF datapack")
        Mark("MR source change, preserved ZIP selection, concurrent identical files, reused upgrade, rename race, CF datapack OK")
    End Sub
End Module
