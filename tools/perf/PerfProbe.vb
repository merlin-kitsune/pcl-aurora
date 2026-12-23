Imports System.Diagnostics
Imports System.Windows.Threading
Imports System.Globalization

Friend Module PerfProbe
    Private ReadOnly home As String = Environment.GetEnvironmentVariable("PCL_PERF") & "\"
    Private ReadOnly output As String = home & "measure.tsv"
    Private ReadOnly Diagnostics As New ConcurrentQueue(Of String)
    Private stamps As New List(Of String)
    Private ReadOnly sw As New Stopwatch
    Private Sub log(s As String)
        IO.File.AppendAllText(output, s & vbLf, New Text.UTF8Encoding(False))
    End Sub
    Public Sub mark(s As String)
        SyncLock stamps
            stamps.Add(s & "=" & sw.Elapsed.TotalMilliseconds.ToString("F2"))
        End SyncLock
    End Sub
    Public Sub Failed(ex As Exception)
        log("ERROR " & ex.ToString())
        Environment.Exit(10)
    End Sub
    Public Sub Execute()
        Try
            If Not IO.File.Exists(home & "isolated") Then Environment.Exit(11)
            IO.File.WriteAllText(output, "label" & vbTab & "n" & vbTab & "call_ms" & vbTab & "input_ms" & vbTab & "gen0" & vbTab & "rows" & vbTab & "details" & vbLf)
            MeloongCore.Main.Init("PclBench")
            MeloongCore.Wpf.Main.Init()
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture
            Logger.Instance = New WatchLog
            UiDiagnostics.Start(Application.Current.Dispatcher)
            _McFolderSelected = home & "game\"
            IO.Directory.CreateDirectory(PathTemp & "Cache\")
            If Not RunInUi() Then Throw New Exception("wrong thread")
            Application.Current.Dispatcher.BeginInvoke(DispatcherPriority.Normal, New Action(AddressOf MainRun))
        Catch ex As Exception
            Failed(ex)
        End Try
    End Sub
    Private ExpectedLock As Integer
    Private Class WatchLog
        Inherits BaseLogger
        Public Overrides Sub HandleBehavior(rawMessage As String, formattedMessage As String, behavior As LogBehavior, ex As Exception)
            If ex IsNot Nothing Then
                Dim Cause = ex.GetBaseException()
                If TypeOf Cause Is IO.IOException AndAlso Cause.Message.Contains("inactive-1.0.jar.disabled") AndAlso
                   Cause.Message.Contains("正被占用") AndAlso Interlocked.CompareExchange(ExpectedLock, 2, 1) = 1 Then Return
                Failed(ex)
            End If
            If rawMessage IsNot Nothing AndAlso (rawMessage.StartsWith("[UI 卡顿]") OrElse rawMessage.StartsWith("[性能]")) Then Diagnostics.Enqueue(rawMessage)
        End Sub
    End Class
    Private Function project(slug As String, Optional loaders As ModLoaders = ModLoaders.Fabric) As ResourceProject
        Dim data As New JObject From {{"RawName", slug}, {"Description", "example"}, {"Slug", slug}, {"Id", slug}, {"Types", CInt(ResourceTypes.Mod)}, {"Platform", CInt(ResourcePlatforms.Modrinth)}, {"ModLoaders", CInt(loaders)}, {"Tags", New JArray("Tools")}, {"LastUpdate", Date.Now}, {"DownloadCount", 42}}
        Return New ResourceProject(data)
    End Function
    Private Function releases(count As Integer, span As Integer) As List(Of ResourceVersion)
        Return Enumerable.Range(1, count).Select(Function(i) New ResourceVersion With {.Id = i.ToString(), .Display = "Mod " & i, .ReleaseType = ResourceVersion.ReleaseTypes.Release, .Version = i.ToString(), .FileName = "mod-" & i & ".jar", .GameVersions = Enumerable.Range(0, span).Select(Function(k) "1." & (15 + ((k + i) Mod 7)) & ".1").ToList(), .ResourceType = ResourceTypes.Mod, .ModLoaders = ModLoaders.Fabric, .ReleaseDate = Date.Now.AddDays(-i), .DownloadUrls = New List(Of String) From {"https://example.invalid/mod.jar"}}).ToList()
    End Function
    Private Sub Layout(el As FrameworkElement)
        el.Measure(New Size(780, 530))
        el.Arrange(New Rect(0, 0, 780, 530))
        el.UpdateLayout()
    End Sub
    Private Sub Pump(label As String, n As Integer, launch As Action, done As Func(Of Boolean))
        Dim f As New DispatcherFrame()
        Dim beat As New DispatcherTimer(DispatcherPriority.Input) With {.Interval = TimeSpan.FromMilliseconds(10)}
        Dim peak As Double = 0, last As Double = 0, peakAt As Double = 0
        Dim ticks As Integer = 0, g = GC.CollectionCount(0)
        stamps.Clear()
        AddHandler beat.Tick, Sub()
                                  Dim nowMs = sw.Elapsed.TotalMilliseconds
                                  If nowMs - last > peak Then peakAt = last
                                  peak = Math.Max(peak, nowMs - last)
                                  last = nowMs
                                  ticks += 1
                                  If done() OrElse nowMs > 40000 Then f.Continue = False
                              End Sub
        sw.Restart()
        beat.Start()
        launch()
        mark("start-returned")
        Dispatcher.PushFrame(f)
        beat.Stop()
        sw.Stop()
        If Not done() Then Throw New Exception("timeout " & label)
        stamps.Add("peak-start=" & peakAt.ToString("F2"))
        mark("ticks" & ticks)
        log(String.Join(vbTab, label, n.ToString(), sw.Elapsed.TotalMilliseconds.ToString("F2"), peak.ToString("F2"), (GC.CollectionCount(0) - g).ToString(), If(FrmInstanceMod?.PanList.Children.Count, 0).ToString(), String.Join(",", stamps)))
    End Sub
    Private Sub Transfer()
        Dim fpath = home & "game\received.jar"
        If IO.File.Exists(fpath) Then IO.File.Delete(fpath)
        Dim address = Environment.GetEnvironmentVariable("BENCH_URL")
        If Not address.StartsWith("http://127.0.0.1:") Then Throw New Exception("loopback only")
        Dim rv As New ResourceVersion With {.DownloadUrls = New List(Of String) From {address}, .FileName = "probe.jar", .ResourceType = ResourceTypes.Mod, .Hash = Environment.GetEnvironmentVariable("BENCH_HASH"), .Size = 65536}
        Dim item As LoaderCombo(Of Integer) = Nothing
        Pump("net-slow", 65536, Sub()
                                    Dim tasks As New List(Of LoaderBase) From {New LoaderDownload("fixture", {rv.ToNetFile(fpath, ResourceVersion.DownloadReason.Standalone)}) With {.ProgressWeight = 6, .Block = True}}
                                    item = New LoaderCombo(Of Integer)("test", tasks)
                                    item.Start(1)
                                    LoaderTaskbarAdd(item)
                                End Sub, Function()
                                             Dim p = LoaderTaskbarProgressGet()
                                             Return item.State <> LoadState.Loading
                                         End Function)
        If item.State <> LoadState.Finished OrElse Not IO.File.Exists(fpath) Then Throw New Exception("network " & item.State.ToString(), item.Error)
    End Sub
    Private Sub UpdateFlow(pm As PageInstanceResources, n As Integer)
        Dim instance As New McInstance(home & "game\versions\bench" & n) With {.Version = New McVersion("1.20.1")}
        IO.Directory.CreateDirectory(instance.PathVersion & "PCL")
        IO.File.WriteAllText(instance.PathVersion & "PCL\Setup.ini", "VersionArgumentIndieV2:True" & vbCrLf)
        PageInstanceLeft.Instance = instance
        Dim dir = instance.PathVersion & "mods\"
        IO.Directory.CreateDirectory(dir)
        If Not PathUtils.IsSame(dir, instance.PathIndie & "mods\") Then Throw New Exception("invalid fixture root")
        Dim dest = dir & "bench-2.0.jar"
        For Each f In {dest, PathTemp & "mods\bench-2.0.jar"}
            If IO.File.Exists(f) Then IO.File.Delete(f)
        Next
        For i = 1 To n - 1
            Dim path = dir & "extra-" & i & ".jar"
            If Not IO.File.Exists(path) Then IO.File.WriteAllText(path, "placeholder")
        Next
        If n = 100 Then IO.File.WriteAllText(dir & "extra-2.jar.disabled", "duplicate")
        Dim entry As New LocalResourceFile(dir & "bench-1.0.jar")
        IO.File.WriteAllText(entry.File.FullName, "before")
        Dim address = Environment.GetEnvironmentVariable("BENCH_URL")
        If Not address.StartsWith("http://127.0.0.1:") Then Throw New Exception("loopback only")
        entry.ProjectVersion = New ResourceVersion With {.FileName = "bench-1.0.jar"}
        entry.UpdateFile = New ResourceVersion With {.FileName = "bench-2.0.jar", .ResourceType = ResourceTypes.Mod, .DownloadUrls = New List(Of String) From {address}, .Size = 65536, .Hash = Environment.GetEnvironmentVariable("BENCH_HASH")}
        Settings.Entries("HintUpdateMod").Set(True, Nothing)
        FrmInstanceMod = pm
        Pump("reload", n, Sub() pm.ReloadModList(True), Function() LocalResourceLoader.State <> LoadState.Loading AndAlso LocalResourceLoader.LoadingState <> MyLoading.MyLoadingState.Run)
        If pm.PanList.ItemCount <> n OrElse pm.PanList.Children.Count < 1 Then Throw New Exception("no rows")
        If n = 100 AndAlso LocalResourceLoader.Output.Any(Function(m) Not m.IsEnabled) Then Throw New Exception("duplicate precedence")
        Dim OldItem = pm.PanList.Children.OfType(Of MyLocalModItem).First(Function(row) row.Entry.File.Name = "extra-1.jar")
        pm.SwipeSelect(1, 2, True)
        Pump("update-one", n, Sub()
                                  pm.UpdateMods({entry})
                                  If pm.CardSelect.IsEnabled OrElse pm.PanAllBack.IsEnabled Then Throw New Exception("editing during update")
                              End Sub, Function()
                                           Dim p = LoaderTaskbarProgressGet()
                                           Return Not PageInstanceResources.UpdatingInstanceModFolders.ContainsKey(dir) AndAlso LocalResourceLoader.State <> LoadState.Loading AndAlso LocalResourceLoader.LoadingState <> MyLoading.MyLoadingState.Run
                                       End Function)
        If LocalResourceLoader.State <> LoadState.Finished OrElse Not IO.File.Exists(dest) OrElse New IO.FileInfo(dest).Length <> 65536 OrElse pm.PanList.ItemCount <> n OrElse pm.PanList.Children.Count > 20 Then Throw New Exception("bad result " & LocalResourceLoader.State.ToString() & " / " & pm.PanList.Children.Count, LocalResourceLoader.Error)
        If Not pm.CardSelect.IsEnabled OrElse Not pm.PanAllBack.IsEnabled Then Throw New Exception("editing after update")
        If Not pm.PanList.Children.Contains(OldItem) OrElse Not OldItem.Checked OrElse pm.SelectedMods.Count <> 2 Then Throw New Exception("selection or reuse")
        If LocalResourceLoader.Output.Any(Function(m) m.File.Name = "bench-1.0.jar") OrElse Not LocalResourceLoader.Output.Any(Function(m) m.File.Name = "bench-2.0.jar") Then Throw New Exception("stale data")
        pm.ChangeAllSelected(True)
        If pm.SelectedMods.Count <> n Then Throw New Exception("select all")
    End Sub
    Private Sub Mounted(pm As PageInstanceResources)
        Dim param As New System.Windows.Interop.HwndSourceParameters("PCL perf fixture") With {.WindowStyle = &H80000000, .Width = 780, .Height = 530}
        Using host As New System.Windows.Interop.HwndSource(param)
            Dim scroll = pm.PanBack
            pm.PanAllBack.Children.Remove(scroll)
            pm.PanListBack.Children.Remove(pm.PanList)
            FrmInstanceMod = pm
            scroll.Content = pm.PanList
            host.RootVisual = scroll
            Layout(scroll)
            For Each n In {100, 400, 800, 1600, 3200}
                scroll.ScrollToTop()
                scroll.UpdateLayout()
                UpdateFlow(pm, n)
                Pump("scroll-end", n, Sub() scroll.ScrollToEnd(), Function() scroll.VerticalOffset > 0 AndAlso scroll.VerticalOffset = scroll.ScrollableHeight)
                Dim Last = LocalResourceLoader.Output.Last()
                Dim Tail = pm.PanList.Children.OfType(Of MyLocalModItem).First(Function(row) row.Entry Is Last)
                If Not Tail.Checked OrElse Tail.TranslatePoint(New Point(), scroll).Y > 530 OrElse pm.PanList.Children.Count > 20 Then Throw New Exception("last row")
                If n = 800 Then
                    Dim position = scroll.VerticalOffset
                    pm.Filter = PageInstanceResources.FilterType.Enabled
                    Pump("refresh-scrolled", n, Sub() pm.ReloadModList(True), Function() LocalResourceLoader.State <> LoadState.Loading AndAlso LocalResourceLoader.LoadingState <> MyLoading.MyLoadingState.Run)
                    If scroll.VerticalOffset <> position OrElse pm.PanList.ItemCount <> n OrElse pm.SelectedMods.Count <> n OrElse pm.Filter <> PageInstanceResources.FilterType.Enabled Then Throw New Exception("lost scroll or selection")
                    pm.Filter = PageInstanceResources.FilterType.All
                    Last = LocalResourceLoader.Output.Last()
                End If
                pm.ChangeAllSelected(False)
                pm.EDMods({Last}, False)
                pm.Filter = PageInstanceResources.FilterType.Disabled
                If pm.PanList.ItemCount <> 1 Then Throw New Exception("disabled filter")
                pm.EDMods({LocalResourceLoader.Output.Last()}, True)
                If pm.PanList.ItemCount <> 1 Then Throw New Exception("toggled row")
                pm.Filter = PageInstanceResources.FilterType.All
                pm.SearchBox.Text = "bench-2.0.jar"
                If pm.PanList.ItemCount < 1 Then Throw New Exception("search")
                If n = 100 Then
                    pm.SearchBox.Text = "extra"
                    pm.Filter = PageInstanceResources.FilterType.Enabled
                    pm.ChangeAllSelected(True)
                    Dim selected = pm.SelectedMods.Count
                    If selected < 2 Then Throw New Exception("multi-match search")
                    Dim target = LocalResourceLoader.Output.First(Function(m) m.File.Name = "extra-1.jar")
                    pm.EDMods({target}, False)
                    Dim changed = LocalResourceLoader.Output.First(Function(m) m.EnabledName = target.EnabledName)
                    Dim newMatch = LocalResourceLoader.Output.First(Function(m) m.File.Name = "bench-2.0.jar")
                    If pm.RowIndex(newMatch) >= 0 Then Throw New Exception("fixture already matches")
                    newMatch.Project = project("extra")
                    For Each complete In {False, True}
                        pm.MetadataChanged(LocalResourceLoader.Output, complete)
                        If pm.RowIndex(newMatch) < 0 OrElse pm.SelectedMods.Contains(newMatch.EnabledName) Then Throw New Exception("late search result")
                        If pm.RowIndex(changed) < 0 OrElse Not pm.SelectedMods.Contains(changed.EnabledName) OrElse pm.SelectedMods.Count <> selected Then Throw New Exception("lost toggled search match")
                    Next
                    pm.Filter = PageInstanceResources.FilterType.All
                    pm.Filter = PageInstanceResources.FilterType.Enabled
                    If pm.RowIndex(changed) >= 0 Then Throw New Exception("stale search exception")
                    pm.Filter = PageInstanceResources.FilterType.All
                    pm.EDMods({changed}, True)
                End If
                pm.SearchBox.Text = ""
            Next
            BatchUpdate(pm)
            ReturnAfterSwitch(pm)
            HashesAndCache()
            host.RootVisual = Nothing
            FrmInstanceMod = Nothing
        End Using
    End Sub

    Private Sub DeleteSharing()
        Dim Source = IO.Path.Combine(home, "game", "original.jar")
        Dim Other = IO.Path.Combine(home, "game", "locked.jar.disabled")
        IO.File.WriteAllText(Source, "first")
        IO.File.WriteAllText(Other, "second")
        Dim Files = {Source, Other}
        Dim Work As Task = Nothing
        Pump("delete-sharing", Files.Length,
             Sub()
                 Work = Task.Run(
                     Sub()
                         Using Reader = IO.File.Open(Source, IO.FileMode.Open, IO.FileAccess.Read, IO.FileShare.Read Or IO.FileShare.Delete)
                             PackDirectory.WaitForDeleteSharing(Files, CancellationToken.None)
                         End Using
                         Using Reader = IO.File.Open(Other, IO.FileMode.Open, IO.FileAccess.Read, IO.FileShare.Read)
                             Using StopWaiting As New CancellationTokenSource(150)
                                 Try
                                     PackDirectory.WaitForDeleteSharing(Files, StopWaiting.Token)
                                     Throw New Exception("sharing violation ignored")
                                 Catch ex As OperationCanceledException When StopWaiting.IsCancellationRequested
                                 End Try
                             End Using
                             Try
                                 PackDirectory.WaitForDeleteSharing(Files, CancellationToken.None)
                                 Throw New Exception("busy file accepted")
                             Catch ex As IO.IOException When ex.Message.Contains(IO.Path.GetFileName(Other))
                             End Try
                         End Using
                         PackDirectory.WaitForDeleteSharing(Files, CancellationToken.None)
                         If IO.File.ReadAllText(Source) <> "first" OrElse IO.File.ReadAllText(Other) <> "second" Then Throw New Exception("original files changed")
                     End Sub)
             End Sub, Function() Work.IsCompleted)
        Work.GetAwaiter().GetResult()
    End Sub

    Private Sub BatchUpdate(pm As PageInstanceResources)
        Dim dir = PageInstanceLeft.Instance.PathIndie & "mods\"
        Dim batch As New List(Of LocalResourceFile)
        For Each name In {"active", "inactive", "skip"}
            Dim entry As New LocalResourceFile(dir & name & "-1.0.jar" & If(name = "inactive", ".disabled", ""))
            IO.File.WriteAllText(entry.File.FullName, "old")
            entry.ProjectVersion = New ResourceVersion With {.FileName = name & "-1.0.jar"}
            If name <> "skip" Then
                entry.UpdateFile = New ResourceVersion With {
                    .FileName = name & "-2.0.jar", .ResourceType = ResourceTypes.Mod,
                    .DownloadUrls = New List(Of String) From {Environment.GetEnvironmentVariable("BENCH_URL")},
                    .Size = 65536, .Hash = Environment.GetEnvironmentVariable("BENCH_HASH")}
            End If
            batch.Add(entry)
        Next
        Dim Finished = Function() As Boolean
                           Dim p = LoaderTaskbarProgressGet()
                           Return Not PageInstanceResources.UpdatingInstanceModFolders.ContainsKey(dir) AndAlso
                               LocalResourceLoader.State <> LoadState.Loading AndAlso LocalResourceLoader.LoadingState <> MyLoading.MyLoadingState.Run
                       End Function
        '锁住批次最后一个待更新的文件，确认前一个文件也没有被移动，随后释放占用并重试。
        Using Reader = IO.File.Open(batch(1).File.FullName, IO.FileMode.Open, IO.FileAccess.Read, IO.FileShare.Read)
            Interlocked.Exchange(ExpectedLock, 1)
            ' 失败状态可能先于工作线程的异常日志到达，等待两者后再复用本批次。
            Pump("update-batch-locked", batch.Count, Sub() pm.UpdateMods(batch),
                 Function() Finished() AndAlso Volatile.Read(ExpectedLock) = 2)
            If Interlocked.Exchange(ExpectedLock, 0) <> 2 OrElse Not pm.PanAllBack.IsEnabled OrElse
                IO.File.Exists(dir & "active-2.0.jar") OrElse IO.File.Exists(dir & "inactive-2.0.jar.disabled") OrElse
                batch.Any(Function(it) IO.File.ReadAllText(it.File.FullName) <> "old") Then Throw New Exception("busy batch")
        End Using
        Pump("update-batch", batch.Count, Sub() pm.UpdateMods(batch), Finished)
        If Not IO.File.Exists(dir & "active-2.0.jar") OrElse Not IO.File.Exists(dir & "inactive-2.0.jar.disabled") OrElse
            Not IO.File.Exists(dir & "skip-1.0.jar") OrElse IO.File.Exists(batch(0).File.FullName) OrElse IO.File.Exists(batch(1).File.FullName) Then Throw New Exception("batch result")
    End Sub

    Private Sub ReturnAfterSwitch(pm As PageInstanceResources)
        'A 正在更新时只打开 B 的管理首页，不在 B 上启动另一个 Mod 加载器。
        Dim first = PageInstanceLeft.Instance
        Dim other As New McInstance(home & "game\versions\lite")
        Dim folder = first.PathIndie & "mods\"
        Dim waiting = PageInstanceResources.UpdatingInstanceModFolders
        If Not waiting.TryAdd(folder, 0) Then Throw New Exception("update already running")
        Pump("switch-wait", 1, Sub() pm.ReloadModList(True), Function() pm.Load.Text = "正在更新 Mod")
        PageInstanceLeft.Instance = other
        IO.File.WriteAllText(folder & "returned.jar", "updated")
        Dim finished = Function() LocalResourceLoader.State <> LoadState.Loading AndAlso LocalResourceLoader.LoadingState <> MyLoading.MyLoadingState.Run
        Pump("switch-discard", 1, Sub() waiting.TryRemove(folder, Nothing), finished)
        If pm.PanAllBack.IsEnabled OrElse pm.CardSelect.IsEnabled Then Throw New Exception("stale controls")
        PageInstanceLeft.Instance = first
        Pump("switch-return", 1, Sub() pm.ReloadModList(), finished)
        If Not pm.PanAllBack.IsEnabled OrElse Not pm.CardSelect.IsEnabled OrElse LocalResourceLoader.Output Is Nothing OrElse
            Not LocalResourceLoader.Output.Any(Function(m) m.File.Name = "returned.jar") Then Throw New Exception("lost scan after switching back")
        pm.Filter = PageInstanceResources.FilterType.CanUpdate
        Dim published = LocalResourceLoader.Output
        PageInstanceLeft.Instance = other
        published.First().ProjectVersion = releases(1, 1).First()
        published.First().UpdateFile = releases(2, 1).Last()
        pm.MetadataChanged(published, True)
        If pm.PanList.ItemCount <> 0 Then Throw New Exception("metadata leaked")
        PageInstanceLeft.Instance = first
        Pump("switch-metadata", 1, Sub() pm.ReloadModList(), finished)
        If pm.PanList.ItemCount <> 1 Then Throw New Exception("lost metadata after switching back")
        pm.Filter = PageInstanceResources.FilterType.All
    End Sub

    Public Files As List(Of ResourceVersion)
    Public RenderingCount As Integer
    Private Sub DownloadGroups()
        For Each n In {10, 1000, 2000}
            Files = releases(n, 4)
            For i = 0 To n - 1
                Dim j = i
                Files(i).GameVersions = Enumerable.Range(0, 16).Select(Function(k) "1." & (18 + (((k + j) Mod 24) \ 6)) & "." & ((k + j) Mod 6)).ToList()
            Next
            For Each target In {"", "1.20.1"}
                Dim page As New PageDownloadResourceDetail()
                Dim source = project("demo")
                RenderingCount = 0
                Pump(If(target = "", "wide-all", "wide-filter"), n, Sub() page.Probe(source, target, ModLoaders.None), AddressOf page.ProbeFinished)
                If page.PanResults.Children.Count <> If(target = "", 24, 6) OrElse RenderingCount <> 1 Then Throw New Exception("unexpected initial grouping " & page.PanResults.Children.Count & " / " & RenderingCount)
                If target <> "" Then
                    Dim card = DirectCast(page.PanResults.Children(0), MyCard)
                    If Not card.Title.EndsWith("（所选版本）") Then Throw New Exception("selected group")
                    Dim rows = DirectCast(card.SwapControl, StackPanel).Children.OfType(Of MyVirtualList).Single()
                    If rows.ItemCount <> Files.Where(Function(v) v.GameVersions.Contains("1.20.1")).Count() Then Throw New Exception("group count")
                    DirectCast(page.PanFilter.Children(0), MyRadioButton).Checked = True
                    If page.PanResults.Children.Count <> 24 OrElse RenderingCount <> 2 Then Throw New Exception("filter change")
                End If
            Next
        Next
        Files = releases(120, 1)
        For Each file In Files
            file.GameVersions = New List(Of String) From {"1.20.1", "1.20.1"}
            file.ModLoaders = ModLoaders.Fabric Or ModLoaders.Forge
        Next
        Dim both As New PageDownloadResourceDetail()
        Dim mixed = project("mixed", ModLoaders.Fabric Or ModLoaders.Forge)
        RenderingCount = 0
        Pump("multi-loader", 120, Sub() both.Probe(mixed, "1.20.1", ModLoaders.Forge), AddressOf both.ProbeFinished)
        If both.PanResults.Children.Count <> 2 OrElse both.PanFilter.Children.Count <> 0 OrElse RenderingCount <> 1 Then Throw New Exception("loader filter")
        Dim singlePage As New PageDownloadResourceDetail()
        Pump("single-card", 120, Sub() singlePage.Probe(project("solo"), "", ModLoaders.None), AddressOf singlePage.ProbeFinished)
        Dim onlyCard = DirectCast(singlePage.PanResults.Children(0), MyCard)
        Dim panel = DirectCast(onlyCard.SwapControl, StackPanel).Children.OfType(Of MyVirtualList).Single()
        If onlyCard.IsSwapped OrElse panel.ItemCount <> 120 Then Throw New Exception("single card did not expand")
        Dim param As New System.Windows.Interop.HwndSourceParameters("Version fixture") With {.WindowStyle = &H80000000, .Width = 780, .Height = 530}
        Using host As New System.Windows.Interop.HwndSource(param)
            DirectCast(panel.Parent, StackPanel).Children.Remove(panel)
            Dim scroll As New ScrollViewer With {.Content = panel}
            host.RootVisual = scroll
            Pump("versions-last", 120, Sub() scroll.ScrollToEnd(), Function() panel.Children.Count > 0 AndAlso scroll.VerticalOffset > 0)
            If panel.Children.Count > 20 OrElse Not panel.Children.OfType(Of MyListItem).Any(Function(item) item.Tag Is Files.Last()) Then Throw New Exception("version list end")
            host.RootVisual = Nothing
        End Using
    End Sub

    Private Sub Instances()
        Dim lite As New McInstance(home & "game\versions\lite")
        Dim config = lite.Config
        Dim setup = lite.PathVersion & "PCL\Setup.ini"
        For Each manage In {False, True}
            Dim hold = If(manage, 1450, 650)
            Dim locked As New IO.FileStream(lite.PathVersion & "lite.jar", IO.FileMode.Open, IO.FileAccess.Read, IO.FileShare.None)
            Dim unlock As New Thread(Sub()
                                         Thread.Sleep(hold)
                                         locked.Dispose()
                                     End Sub)
            unlock.Start()
            Dim pending As Task(Of McInstance) = Nothing
            Pump(If(manage, "manage-locked", "select-locked"), hold,
                Sub() pending = PageInstanceLeft.PrepareInstanceAsync(lite, manage, CancellationToken.None),
                Function() pending.IsCompleted)
            If pending.Result Is Nothing OrElse pending.Result.State = McInstance.McInstanceState.Error OrElse pending.Result.IsLoaded <> manage OrElse lite.IsLoaded Then Throw New Exception("instance preparation")
            If manage Then
                lite.ApplyLoadedInfo(pending.Result)
                If lite.Config IsNot config OrElse Not lite.IsLoaded OrElse lite.State = McInstance.McInstanceState.Error Then Throw New Exception("lost instance data")
            End If
        Next
        If IO.File.Exists(setup) Then Throw New Exception("preview wrote settings")
        Dim fromManifest As New McInstance(lite.PathVersion) With {.Version = New McVersion("1.20.1") With {.OptiFine = "HD_U", .OptiFineAsMod = True}}
        Dim managed As Task(Of McInstance) = Nothing
        Pump("instance-manifest", 1, Sub() managed = PageInstanceLeft.PrepareInstanceAsync(fromManifest, True, CancellationToken.None), Function() managed.IsCompleted)
        fromManifest.ApplyLoadedInfo(managed.Result)
        If Not fromManifest.Version.OptiFineAsMod OrElse fromManifest.Version.OptiFine <> "HD_U" Then Throw New Exception("manifest overwritten")
        Using request As New CancellationTokenSource()
            Dim oldRequest As Task(Of McInstance) = Nothing
            Dim current As Task(Of McInstance) = Nothing
            Using locked As New IO.FileStream(lite.PathVersion & "lite.jar", IO.FileMode.Open, IO.FileAccess.Read, IO.FileShare.None)
                Pump("switch-instance", 2, Sub()
                                               oldRequest = PageInstanceLeft.PrepareInstanceAsync(New McInstance(lite.PathVersion), True, request.Token)
                                               current = PageInstanceLeft.PrepareInstanceAsync(New McInstance(home & "game\versions\many"), True, CancellationToken.None)
                                           End Sub, Function() current.IsCompleted)
                request.Cancel()
            End Using
            Pump("discard-old", 1, Sub() mark("discard"), Function() oldRequest.IsCompleted)
            If current.Result.Name <> "many" OrElse Not oldRequest.IsCanceled Then Throw New Exception("switched instance")
        End Using
        Using request As New CancellationTokenSource()
            request.Cancel()
            Dim canceled = PageInstanceLeft.PrepareInstanceAsync(lite, True, request.Token)
            Pump("canceled", 1, Sub() mark("request"), Function() canceled.IsCompleted)
            If Not canceled.IsCanceled Then Throw New Exception("obsolete request " & canceled.Status.ToString())
        End Using
    End Sub

    Public HashWrites As Integer
    Private ReadOnly AllowMetadata As New ManualResetEventSlim(True)
    Public Function Metadata(url As String, ParamArray args As Object()) As JContainer
        If Not AllowMetadata.Wait(8000) Then Throw New Exception("test metadata timeout")
        If url.Contains("modrinth.com") Then Return New JObject()
        Return New JObject From {{"data", New JObject From {{"exactMatches", New JArray()}}}}
    End Function

    Private Sub HashesAndCache()
        Dim folder = home & "game\mods800\"
        Dim version As New McVersion("1.20.1")
        Dim entries = IO.Directory.GetFiles(folder, "*.jar").Select(Function(path) New LocalResourceFile(path)).ToList()
        Dim cache As New JObject()
        Pump("hash-cold", entries.Count,
            Sub() LocalResourceOnlineLoader.Start((entries, cache, version), True),
            Function() LocalResourceOnlineLoader.State <> LoadState.Loading)
        If LocalResourceOnlineLoader.State <> LoadState.Finished Then Throw LocalResourceOnlineLoader.Error
        If HashWrites <> 14 OrElse IO.File.ReadAllLines(PathTemp & "Cache\ModHash.ini").Length <> 1600 Then Throw New Exception("cold hashes " & HashWrites)
        Dim fingerprint = entries(0).CurseForgeHash
        Dim modHash = entries(0).ModrinthHash
        IniClearCache(PathTemp & "Cache\ModHash.ini")
        Dim warm = entries.Select(Function(entry) New LocalResourceFile(entry.File.FullName)).ToList()
        Pump("hash-warm", warm.Count,
            Sub() LocalResourceOnlineLoader.Start((warm, cache, version), True),
            Function() LocalResourceOnlineLoader.State <> LoadState.Loading)
        If LocalResourceOnlineLoader.State <> LoadState.Finished Then Throw LocalResourceOnlineLoader.Error
        If HashWrites <> 14 OrElse warm(0).ModrinthHash <> modHash OrElse warm(0).CurseForgeHash <> fingerprint Then Throw New Exception("cache reload")
        Dim file = entries(0)
        file.Project = project("metadata")
        file.ProjectVersion = releases(1, 1)(0)
        file.UpdateFile = releases(2, 1)(1)
        file.OnlineDataLoaded = True
        cache(modHash & version.VanillaName & version.ModLoaders) = file.ToJson()
        Dim list As New List(Of LocalResourceFile) From {New LocalResourceFile(file.File.FullName)}
        Dim pm = FrmInstanceMod
        LocalResourceLoader.Output = list
        pm.LoadUIFromLoaderOutput()
        pm.Filter = PageInstanceResources.FilterType.CanUpdate
        Pump("metadata-hit", 1, Sub() LocalResourceOnlineLoader.Start((list, cache, version), True),
            Function() LocalResourceOnlineLoader.State <> LoadState.Loading AndAlso pm.PanList.ItemCount = 1)
        If list(0).Project Is Nothing OrElse Not list(0).HasUpdate Then Throw New Exception("missing metadata")
        pm.ChangeAllSelected(True)
        Dim nextList As New List(Of LocalResourceFile) From {New LocalResourceFile(file.File.FullName)}
        LocalResourceLoader.Output = nextList
        Pump("metadata-selection", 1, Sub()
                                          LocalResourceOnlineLoader.Start((nextList, cache, version), True)
                                          pm.LoadUIFromLoaderOutput()
                                      End Sub, Function() LocalResourceOnlineLoader.State <> LoadState.Loading AndAlso pm.PanList.ItemCount = 1)
        If pm.SelectedMods.Count <> 1 OrElse Not pm.SelectedMods.Contains(file.EnabledName) Then Throw New Exception("lost metadata selection")
        '留一个文件走模拟网络，先由缓存恢复选中和位置，再模拟用户滚回顶部。
        For Each cached In entries.Take(64)
            cache(cached.ModrinthHash & version.VanillaName & version.ModLoaders) = file.ToJson()
        Next
        Dim previous = entries.Take(64).ToList()
        LocalResourceLoader.Output = previous
        Pump("metadata-many", 64, Sub()
                                      LocalResourceOnlineLoader.Start((previous, cache, version), True)
                                      pm.LoadUIFromLoaderOutput()
                                  End Sub, Function() LocalResourceOnlineLoader.State <> LoadState.Loading AndAlso pm.PanList.ItemCount = 64)
        pm.ChangeAllSelected(True)
        Pump("metadata-bottom", 64, Sub() pm.PanBack.ScrollToEnd(), Function() pm.PanBack.VerticalOffset > 0 AndAlso pm.PanBack.VerticalOffset = pm.PanBack.ScrollableHeight)
        Dim mixed = warm.Take(65).ToList()
        LocalResourceLoader.Output = mixed
        AllowMetadata.Reset()
        Try
            Pump("metadata-partial", 65, Sub()
                                             LocalResourceOnlineLoader.Start((mixed, cache, version), True)
                                             pm.LoadUIFromLoaderOutput()
                                         End Sub, Function() pm.SelectedMods.Count = 64 AndAlso pm.PanBack.VerticalOffset > 0 AndAlso pm.PanList.ItemCount = 64)
            Pump("metadata-top", 65, Sub() pm.PanBack.ScrollToTop(), Function() pm.PanBack.VerticalOffset = 0)
        Finally
            AllowMetadata.Set()
        End Try
        Pump("metadata-finished", 65, Sub() mark("released"), Function() LocalResourceOnlineLoader.State <> LoadState.Loading)
        pm.PanBack.UpdateLayout()
        If pm.SelectedMods.Count <> 64 OrElse pm.PanBack.VerticalOffset <> 0 Then Throw New Exception("late metadata changed view")
        '本轮只有一行先命中，布局会夹到顶部。补齐数据后仍应回到原位置。
        Pump("sparse-bottom", 64, Sub() pm.PanBack.ScrollToEnd(), Function() pm.PanBack.VerticalOffset > 0 AndAlso pm.PanBack.VerticalOffset = pm.PanBack.ScrollableHeight)
        Dim saved = pm.PanBack.VerticalOffset
        Dim sparse = entries.Take(64).Select(Function(m) New LocalResourceFile(m.File.FullName)).ToList()
        Dim one As New JObject From {{modHash & version.VanillaName & version.ModLoaders, file.ToJson()}}
        LocalResourceLoader.Output = sparse
        AllowMetadata.Reset()
        Try
            Pump("sparse-hit", 1, Sub()
                                     LocalResourceOnlineLoader.Start((sparse, one, version), True)
                                     pm.LoadUIFromLoaderOutput()
                                 End Sub, Function() pm.PanList.ItemCount = 1 AndAlso pm.PanBack.VerticalOffset = 0)
            For Each remaining In sparse.Skip(1)
                remaining.FromJson(file.ToJson())
            Next
        Finally
            AllowMetadata.Set()
        End Try
        Pump("sparse-finished", 64, Sub() mark("released"), Function() LocalResourceOnlineLoader.State <> LoadState.Loading AndAlso pm.PanList.ItemCount = 64)
        pm.PanBack.UpdateLayout()
        If pm.SelectedMods.Count <> 64 OrElse pm.PanBack.VerticalOffset <> saved Then Throw New Exception("lost position with partial cache")
        '在第一轮仍待识别时再次扫描。让第二轮先命中缓存，再发布到页面。
        Dim stale = entries.Take(64).Select(Function(m) New LocalResourceFile(m.File.FullName)).ToList()
        Dim fresh = entries.Take(63).Select(Function(m) New LocalResourceFile(m.File.FullName)).ToList()
        LocalResourceLoader.Output = stale
        AllowMetadata.Reset()
        Try
            Pump("rescan-empty", 64, Sub()
                                         LocalResourceOnlineLoader.Start((stale, New JObject(), version), True)
                                         pm.LoadUIFromLoaderOutput()
                                     End Sub, Function() pm.PanList.ItemCount = 0 AndAlso pm.PanBack.VerticalOffset = 0)
            If pm.SelectedMods.Count <> 0 Then Throw New Exception("pending edits")
            LocalResourceLoader.Output = fresh
        Finally
            AllowMetadata.Set()
        End Try
        Pump("rescan-obsolete", 64, Sub() mark("released"), Function() LocalResourceOnlineLoader.State <> LoadState.Loading)
        Pump("rescan-hit", 63, Sub() LocalResourceOnlineLoader.Start((fresh, cache, version), True),
             Function() LocalResourceOnlineLoader.State = LoadState.Finished)
        pm.LoadUIFromLoaderOutput()
        pm.PanBack.UpdateLayout()
        If pm.PanList.ItemCount <> 63 OrElse pm.SelectedMods.Count <> 63 OrElse pm.PanBack.VerticalOffset <= 0 Then Throw New Exception("lost selection after consecutive scans")
        pm.Filter = PageInstanceResources.FilterType.All
        LocalResourceLoader.Output = New List(Of LocalResourceFile)
        pm.LoadUIFromLoaderOutput()
        If pm.PanList.ItemCount <> 0 OrElse pm.PanList.Children.Count <> 0 Then Throw New Exception("empty")
    End Sub

    Private Sub LockedLogos()
        Dim count = If(Environment.GetEnvironmentVariable("PCL_PERF_LONG") = "1", 100, 12)
        Dim logos = Enumerable.Range(1, count).Select(Function(i) New MyImage()).ToList()
        Dim urls = Enumerable.Range(1, count).Select(Function(i) Environment.GetEnvironmentVariable("BENCH_URL") & "?icon=" & i).ToList()
        Dim paths = urls.Select(Function(url) PathTemp & "MyImage\" & url.GetStableHashCode() & ".png").ToList()
        IO.Directory.CreateDirectory(PathTemp & "MyImage")
        For i = 0 To count - 1
            IO.File.Copy(home & "src\Plain Craft Launcher 2\Images\Icons\NoIcon.png", paths(i), True)
            logos(i).BeginInit()
            logos(i).EndInit()
        Next
        Pump("locked-icons", count, Sub()
                                        For i = 0 To count - 1
                                            Dim locked As New IO.FileStream(paths(i), IO.FileMode.Open, IO.FileAccess.Read, IO.FileShare.None)
                                            Dim unlock As New Thread(Sub()
                                                                         Thread.Sleep(80)
                                                                         locked.Dispose()
                                                                     End Sub)
                                            unlock.Start()
                                            logos(i).Source = urls(i)
                                        Next
                                    End Sub, Function() logos.All(Function(img) img.ActualSource IsNot Nothing AndAlso img.ActualSource.StartsWith(PathTemp)))
        Dim replacement As New MyImage()
        replacement.BeginInit()
        replacement.EndInit()
        replacement.Source = urls(0)
        replacement.Source = PathImage & "Icons/NoIcon.png"
        Dim watch = Stopwatch.StartNew()
        Pump("icon-rebind", 1, Sub() mark("new-source"), Function() watch.ElapsedMilliseconds >= 300)
        If replacement.ActualSource <> replacement.Source Then Throw New Exception("stale bitmap")
        For i = 0 To count - 1
            If logos(i).ActualSource <> paths(i) OrElse DirectCast(logos(i), Image).Source Is Nothing Then Throw New Exception("wrong icon")
        Next
    End Sub

    Public ImageLoaders As Integer
    Private Sub SharedDownload()
        Dim url = Environment.GetEnvironmentVariable("BENCH_URL").Replace("/probe.jar", "/icon.png")
        Dim path = PathTemp & "MyImage\" & url.GetStableHashCode() & ".png"
        Dim images = Enumerable.Range(1, 18).Select(Function(i) New MyImage()).ToList()
        Pump("shared-icons", images.Count, Sub()
            For Each img In images
                img.BeginInit()
                img.EndInit()
                img.Source = url
                If img.FileSource <> path Then Throw New Exception("placeholder captured for install")
            Next
        End Sub, Function() ImageLoaders > 0)
        For Each img In images.Take(6)
            img.Source = Nothing
        Next
        Pump("shared-finished", 12, Sub() mark("rebound"),
             Function() images.Skip(6).All(Function(img) img.ActualSource = path) AndAlso MyImage.Downloads.IsEmpty)
        Dim bitmap = DirectCast(images.Last(), Image).Source
        If ImageLoaders <> 1 OrElse Not IO.File.Exists(path) OrElse bitmap Is Nothing OrElse Not bitmap.IsFrozen OrElse
            images.Skip(6).Any(Function(img) DirectCast(img, Image).Source IsNot bitmap) OrElse
            images.Take(6).Any(Function(img) img.ActualSource IsNot Nothing) Then Throw New Exception("unexpected shared downloads " & ImageLoaders)
    End Sub

    Private Sub Stall()
        Dim idle = Stopwatch.StartNew()
        Pump("idle", 500, Sub() mark("idle"), Function() idle.ElapsedMilliseconds >= 500)
        Dim ignored As String = Nothing
        While Diagnostics.TryDequeue(ignored)
            log(ignored)
        End While
        Dim duration = If(Environment.GetEnvironmentVariable("PCL_PERF_LONG") = "1", 21200, 1650)
        Pump("synthetic-block", duration, Sub()
                                              Using UiDiagnostics.Track("隔离测试")
                                                  Thread.Sleep(duration)
                                              End Using
                                          End Sub, Function() Diagnostics.Any(Function(msg) msg.Contains("输入已恢复")))
        For Each msg In Diagnostics
            log(msg)
        Next
        If Not Diagnostics.Any(Function(msg) msg.Contains("等待输入") AndAlso msg.Contains("UI 隔离测试")) Then Throw New Exception("no stall marker")
        If Diagnostics.Any(Function(msg) msg.Contains(home)) Then Throw New Exception("path in diagnostic")
    End Sub

    Private Sub MainRun()
        Try
            PageInstanceLeft.Instance = New McInstance(home & "game\versions\lite") With {.Version = New McVersion("1.20.1")}
            Settings.Entries("SystemDebugSkipCopy").Set(True, Nothing)
            Transfer()
            Mounted(New PageInstanceResources())
            DeleteSharing()
            DownloadGroups()
            Instances()
            LockedLogos()
            SharedDownload()
            Stall()
            log("DONE")
            Environment.Exit(0)
        Catch ex As Exception
            Failed(ex)
        End Try
    End Sub
End Module
