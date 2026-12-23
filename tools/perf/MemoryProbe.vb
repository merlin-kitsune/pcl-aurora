' 只在 tools/perf/prepare.py 生成的自进程测试副本中编译。
Friend Module PerfProbe
    Private ReadOnly Home As String = Environment.GetEnvironmentVariable("PCL_PERF") & "\"
    Private ReadOnly Output As String = Home & "measure.tsv"
    Private Const GiB As ULong = 1073741824UL

    Private Sub Record(Message As String)
        IO.File.AppendAllText(Output, Message & vbLf, New Text.UTF8Encoding(False))
    End Sub

    Public Sub Failed(ex As Exception)
        Record("ERROR " & ex.ToString())
        Environment.Exit(10)
    End Sub

    Public Sub Execute()
        Try
            If Not IO.File.Exists(Home & "self-only") OrElse Not IO.File.Exists(Home & "isolated") Then Environment.Exit(11)
            MeloongCore.Main.Init("PclMemoryTest")
            MeloongCore.Wpf.Main.Init()
            _McFolderSelected = Home & "game\"
            Logger.Instance = New WatchLog()
            TestAllocation()
            TestOptimization()
            Record("DONE")
            Environment.Exit(0)
        Catch ex As Exception
            Failed(ex)
        End Try
    End Sub

    Private Class WatchLog
        Inherits BaseLogger
        Public Overrides Sub HandleBehavior(RawMessage As String, FormattedMessage As String, Behavior As LogBehavior, Ex As Exception)
            If Ex IsNot Nothing Then Failed(Ex)
            If RawMessage IsNot Nothing AndAlso RawMessage.Contains("内存优化") Then Record(RawMessage)
        End Sub
    End Class

    Private Sub TestAllocation()
        Dim Instance As New McInstance(Home & "game\versions\memory") With {.Version = New McVersion("1.20.1"), .IsLoaded = True}
        IO.Directory.CreateDirectory(Instance.PathVersion & "PCL")
        IO.File.WriteAllText(Instance.PathVersion & "PCL\Setup.ini", "VersionArgumentIndieV2:True" & vbCrLf)
        Dim Folder = Instance.PathVersion & "mods\"
        IO.Directory.CreateDirectory(Folder)
        For i = 1 To 100
            IO.File.WriteAllText(Folder & i & ".JAR", "mod")
        Next
        IO.File.WriteAllText(Folder & "off.jar.disabled", "disabled")
        IO.File.WriteAllText(Folder & "old.jar.old", "old")
        Settings.Entries("LaunchRamCustom").Set(21, Nothing) '6 GiB
        Settings.Entries("VersionRamCustom").Set(19, Instance) '5 GiB
        Dim Cases = 0
        For Each Modded In {False, True}
            If Modded Then Instance.Version.ModLoaderVersions(ModLoaders.Fabric) = "0.16"
            For Each Available In {2UL * GiB, 8UL * GiB}
                Dim Automatic = If(Modded, If(Available = 2UL * GiB, 2048, 5836), If(Available = 2UL * GiB, 1843, 4300))
                For Each GlobalType In {0, 1}
                    Settings.Entries("LaunchRamType").Set(GlobalType, Nothing)
                    For Each LocalType In {0, 1, 2}
                        Settings.Entries("VersionRamType").Set(LocalType, Instance)
                        Dim Expected = If(LocalType = 2, If(GlobalType = 1, 6144, Automatic), If(LocalType = 1, 5120, Automatic))
                        For Each Enabled In {False, True}
                            Settings.Entries("LaunchArgumentRam").Set(Enabled, Nothing)
                            For Each Mode In {0, 1, 2}
                                Settings.Entries("VersionRamOptimize").Set(Mode, Instance)
                                If GameMemoryPlan.ShouldOptimize(Instance, False) <> If(Mode = 0, Enabled, Mode = 1) OrElse
                                    GameMemoryPlan.ShouldOptimize(Instance, True) Then Throw New Exception("enable or export")
                                Dim Plan As New GameMemoryPlan(Instance, True, Available)
                                If Plan.SizeMiB <> Expected OrElse PageInstanceSetup.GetRam(Instance, Available) <> Plan.SizeGiB OrElse
                                    Math.Floor(PageSetupLaunch.GetRam(Instance, False, Available) * 1024) <> If(GlobalType = 1, 6144, Automatic) Then
                                    Throw New Exception($"allocation {Plan.Mode} {Plan.SizeMiB} expected {Expected}")
                                End If
                                Cases += 1
                            Next
                        Next
                    Next
                Next
            Next
        Next
        Record($"分配、预览、继承和开关组合通过 {Cases}")
        Settings.Entries("VersionRamType").Set(0, Instance)
        Instance.Version = New McVersion("1.12.2")
        Instance.Version.ModLoaderVersions(ModLoaders.Forge) = "14.23.5"
        Dim Missing As New GameMemoryPlan(Instance, True, 8UL * GiB)
        If Missing.ModCountIncomplete OrElse Missing.ModCount.GetValueOrDefault() <> 100 Then Throw New Exception("missing folder")
        IO.Directory.CreateDirectory(Folder & "1.12.2")
        IO.Directory.CreateDirectory(Folder & "1.12.1")
        IO.File.WriteAllText(Folder & "1.12.1\wrong.jar", "wrong")
        IO.File.WriteAllText(Folder & "1.12.2\off.jar.disabled", "disabled")
        For i = 1 To 100
            IO.File.WriteAllText(Folder & "1.12.2\" & i & If(i Mod 2 = 0, ".zip", ".litemod"), "mod")
        Next
        Dim Legacy As New GameMemoryPlan(Instance, True, 8UL * GiB)
        If Legacy.ModCount.GetValueOrDefault() <> 200 OrElse Legacy.SizeMiB <= 5836 Then Throw New Exception("legacy Forge count")
        For Each Failure In {"attributes", "denied", "removed"}
            Environment.SetEnvironmentVariable("PCL_PROBE_DIR_ERROR", Failure)
            Dim Fallback As New GameMemoryPlan(Instance, True, 8UL * GiB)
            If Not Fallback.ModCountIncomplete OrElse Fallback.ModCount.GetValueOrDefault() <> 100 OrElse
               Fallback.SizeMiB <> 5836 Then Throw New Exception("directory fallback")
        Next
        Environment.SetEnvironmentVariable("PCL_PROBE_DIR_ERROR", Nothing)
        IO.Directory.CreateDirectory(Folder & "1.12")
        IO.Directory.CreateDirectory(Folder & "1.12.0")
        IO.File.WriteAllText(Folder & "1.12\simple.jar", "mod")
        IO.File.WriteAllText(Folder & "1.12.0\first.jar", "mod")
        IO.File.WriteAllText(Folder & "1.12.0\second.jar", "mod")
        For Each VersionName In {"1.12", "1.12.0"}
            Instance.Version = New McVersion(VersionName)
            Instance.Version.ModLoaderVersions(ModLoaders.Forge) = "14.23.5"
            Dim Count = New GameMemoryPlan(Instance, True, 8UL * GiB).ModCount.GetValueOrDefault()
            If Count <> If(VersionName = "1.12", 101, 102) Then Throw New Exception("Forge version folders")
        Next
        Instance.Version = New McVersion("1.20.1")
        Instance.Version.ModLoaderVersions(ModLoaders.Forge) = "47"
        Dim Modern As New GameMemoryPlan(Instance, True, 8UL * GiB)
        If Modern.ModCount.GetValueOrDefault() <> 100 OrElse Modern.SizeMiB <> 5836 Then Throw New Exception("modern count")
        Record($"旧 Forge 子目录测试，100 个 Mod 为 {Modern.SizeMiB} MiB，200 个为 {Legacy.SizeMiB} MiB")
        Dim Args As New List(Of String) From {"-Xmx5836m", "-XX:MaxHeapSize=1G", """-Xmx512m""", "-Xms256m", "-Dtext=-Xmx42m"}
        If Modern.ApplyTo(Args) <> 3 OrElse Not Args.SequenceEqual({"-Xms256m", "-Dtext=-Xmx42m", "-Xmx5836m"}) Then Throw New Exception("heap arguments")
        Dim AfterStart As New GameMemoryPlan(Instance, True, 2UL * GiB)
        If AfterStart.SizeMiB <> 2048 OrElse Modern.SizeMiB <> 5836 Then Throw New Exception("snapshot changed")
        Record("堆参数去重和分配快照通过")
    End Sub

    Private Sub TestOptimization()
        MemoryOptimizer.VerifyEligibility()
        Record("窗口筛选和进程归属检查通过")
        Dim Canceled = False
        Try
            MemoryOptimizer.Optimize(New CancellationToken(True))
        Catch ex As OperationCanceledException
            Canceled = True
        End Try
        If Not Canceled Then Throw New Exception("cancellation")
        If New MemoryOptimizer.Result(0, 1, 0, 0, 64, False).ExitCode <> -1 OrElse
            New MemoryOptimizer.Result(1, 0, 0, 0, 64, False).ExitCode <> 0 OrElse
            New MemoryOptimizer.Result(1, 0, 96, 128, 64, False).ExitCode <> 0 OrElse
            New MemoryOptimizer.Result(1, 0, 64, 0, 512, False).ExitCode <> 64 Then Throw New Exception("exit codes")
        Dim Pages(32 * 1024 * 1024 - 1) As Byte
        For i = 0 To Pages.Length - 1 Step 4096
            Pages(i) = 42
        Next
        Dim Result = MemoryOptimizer.Optimize(CancellationToken.None)
        Record(Result.ToString())
        If Result.Trimmed <> 1 OrElse Result.WorkingSetKiB <= 0 Then Throw New Exception("self trim")
        For i = 0 To Pages.Length - 1 Step 4096
            If Pages(i) <> 42 Then Throw New Exception("data lost")
        Next
        For Each Failure In {"1", "0"}
            Environment.SetEnvironmentVariable("PCL_PROBE_OPT_ERROR", Failure)
            Dim Task As New LoaderTask(Of Integer, Integer)("优化测试", AddressOf McLaunchMemoryOptimize)
            Task.WaitForExitTime(5000)
            If Task.State <> LoadState.Finished Then Throw New Exception("launch should continue")
        Next
        Record("取消、失败后继续启动、重试及内存数据校验通过")
    End Sub
End Module
