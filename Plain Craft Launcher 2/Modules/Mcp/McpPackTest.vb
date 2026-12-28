Namespace Mcp
    Friend Module McpPackTest
        Private ReadOnly Busy As New SemaphoreSlim(1)
        Private ReadOnly Closing As New CancellationTokenSource()

        Friend Async Function StopForExitAsync() As Task
            Closing.Cancel()
            Await Busy.WaitAsync()
            Busy.Release()
        End Function

        Friend Function Start(Args As JObject, Invocation As McpInvocation) As JObject
            Dim Artifact = McpTasks.Artifact(CStr(Args("artifactId")))
            Dim Mode = CStr(Args("mode"))
            If Mode <> "verify" AndAlso RestrictMcDownload Then Throw New McpToolException("当前无法安装游戏。")
            Dim Description As String
            Select Case Mode
                Case "verify" : Description = "解压并检查依赖"
                Case "install" : Description = "安装游戏和加载器并检查依赖"
                Case "launch" : Description = "离线试启动并检查窗口响应"
                Case "menu" : Description = "离线启动并验证主菜单"
                Case "world" : Description = "离线启动、验证主菜单并自动创建和进入全新测试世界（会确认该临时世界的原版实验性设置提示）"
                Case Else : Throw New McpToolException("未知测试模式。")
            End Select
            Dim Prompt = $"允许在临时目录中{Description}吗？" & vbCrLf & Path.GetFileName(Artifact.Output) & vbCrLf &
                "不会复制账号或存档。"
            If Mode <> "verify" Then Prompt &= "可能下载游戏并运行第三方安装器。"
            If Mode = "menu" OrElse Mode = "world" Then Prompt &= "将加载 PCL 测试组件检查游戏状态。测试结束会清理临时目录及测试存档。"
            If Mode <> "verify" AndAlso Mode <> "install" Then Prompt &= vbCrLf & "将运行包内 Mod 和脚本，拥有当前用户权限。临时目录不是安全沙箱。只测试可信内容，检查后将自动关闭测试游戏及其启动的 Java 子进程。"
            Return McpActions.Confirm(Prompt, Invocation,
                Function()
                    Dim Status As New McpTasks.Record With {.Stage = "verify", .Cooperative = True}
                    Dim Stepper As New LoaderTask(Of Integer, Integer)("测试导出的整合包",
                        Sub(Worker)
                            If Not Busy.Wait(0) Then Throw New IOException("已有整合包测试在运行。")
                            Try
                                Status.Run(Worker, Sub(Token)
                                                       Using Linked = CancellationTokenSource.CreateLinkedTokenSource(Token, Closing.Token)
                                                           Linked.Token.ThrowIfCancellationRequested()
                                                           Run(Artifact, Mode, Status, Worker, Linked.Token)
                                                       End Using
                                                   End Sub)
                            Finally
                                Busy.Release()
                            End Try
                        End Sub)
                    Dim Job As New LoaderCombo(Of Integer)("整合包测试", {DirectCast(Stepper, LoaderBase)}) With {.OnStateChanged = AddressOf LoaderStateChangedHintOnly}
                    Invocation.CheckConnection()
                    Job.Start(1)
                    LoaderTaskbarAdd(Job)
                    Return McpTasks.Submitted(Job, Status)
                End Function)
        End Function

        Private Sub Run(Artifact As McpTasks.Record, Mode As String, Status As McpTasks.Record, Worker As LoaderTask(Of Integer, Integer), Token As CancellationToken)
            Dim Temp = RequestTaskTempFolder()
            Try
                RunTrial(Artifact, Mode, Status, Worker, Temp, Token)
            Finally
                Try
                    ' 游戏的崩溃报告助手或本地库可能在主进程退出后短暂占用文件。
                    For Attempt = 0 To 12
                        Try
                            McpPackFiles.ClearStage(Temp)
                            Exit For
                        Catch ex As Exception When Attempt < 12 AndAlso
                                (TypeOf ex Is UnauthorizedAccessException OrElse
                                 (TypeOf ex Is IOException AndAlso {2, 3, 32, 33, 145}.Contains(ex.HResult And &HFFFF)))
                            Thread.Sleep(Math.Min(1000, (Attempt + 1) * 200))
                        End Try
                    Next
                Catch ex As Exception
                    Logger.Warn(ex, "清理整合包测试目录失败")
                    If Status.Report IsNot Nothing Then
                        Status.Report("cleanupWarning") = True
                        Status.Report("passed") = False
                    End If
                End Try
            End Try
        End Sub

        Private Sub RunTrial(Artifact As McpTasks.Record, Mode As String, Status As McpTasks.Record, Worker As LoaderTask(Of Integer, Integer),
                             Temp As String, Token As CancellationToken)
            Const Name = "PCL-Test"
            Dim Folder = Directory.CreateDirectory(Path.Combine(Temp, "versions", Name)).FullName & "\"
            Dim Info = McpTrial.Extract(Artifact.Output, Artifact.Digest, Folder, Token)
            Dim Game As New McVersion(Info.Game)
            If Info.Loader <> "" Then Game.ModLoaderVersions.Add(CType([Enum].Parse(GetType(ModLoaders), Info.Loader), ModLoaders), Info.LoaderVersion)
            Status.Stage = "dependencies"
            Dim Analysis As New ModRelationReport(McpContent.Mods(Folder, Game, Token), Info.Game, Game.ModLoaders, Token, checkDuplicates:=True)
            Dim Problems = Analysis.Rows.Where(Function(r) r.Group = ModRelationGroup.Conflict OrElse r.Group = ModRelationGroup.Warning).
                Select(Function(r)
                           Dim Host = If(r.Group = ModRelationGroup.Warning AndAlso String.IsNullOrEmpty(r.FilePath), r.Detail, r.FilePath)
                           Dim Nested = Host.IndexOf("!/", StringComparison.Ordinal)
                           If Nested >= 0 Then Host = Host.Substring(0, Nested)
                           Return New With {Key .issue = r.Title, Key .file = Path.GetFileName(Host)}
                       End Function).Distinct().ToList()
            For Each Item In Info.Files
                Token.ThrowIfCancellationRequested()
                If Item.Path.Split("/"c).Length <> 2 OrElse Not Item.Path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) Then Continue For
                Dim Kind As ResourceTypes
                Select Case Item.Path.Split("/"c)(0)
                    Case "datapacks", "global_data_packs" : Kind = ResourceTypes.DataPack
                    Case "shaderpacks" : Kind = ResourceTypes.Shader
                    Case "resourcepacks" : Kind = ResourceTypes.ResourcePack
                    Case Else : Continue For
                End Select
                Try
                    CheckPackArchive(Path.Combine(Folder, Item.Path), Kind)
                Catch ex As InvalidDataException
                    Problems.Add(New With {Key .issue = "资源压缩包损坏或缺少必要内容", Key .file = Path.GetFileName(Item.Path)})
                End Try
            Next
            Dim Result = JObject.FromObject(New With {.mode = Mode, .minecraft = Info.Game, .loader = Info.Loader,
                .loaderVersion = Info.LoaderVersion, .files = Info.Files.Count, .mods = Analysis.FileCount,
                .skipped = Analysis.SkippedCount, .issues = Problems.Count,
                .examples = Problems.Take(25),
                .passed = Problems.Count = 0 AndAlso Analysis.SkippedCount = 0})
            Worker.Progress = 0.25
            If Mode <> "verify" Then
                Status.Stage = "install"
                Dim Trial = InstallGame(Info, Folder, Name, Token)
                Result("installed") = True
                Worker.Progress = 0.75
                If Mode <> "install" Then
                    Status.Stage = "launch"
                    Dim Outcome = Launch(Trial, Folder, Mode, Info, Status, Token)
                    Dim ChecksPassed = CBool(Result("passed"))
                    For Each Field In Outcome.Properties()
                        Result(Field.Name) = Field.Value
                    Next
                    Result("passed") = ChecksPassed AndAlso CBool(Outcome("passed"))
                End If
            End If
            Status.Report = Result
            Status.Stage = "complete"
        End Sub

        Friend Function InstallGame(Info As ModpackInfo, Folder As String, Name As String, Token As CancellationToken, Optional Owner As LoaderBase = Nothing) As McInstance
            Dim Game As New McVersion(Info.Game)
            If Info.Loader <> "" Then Game.ModLoaderVersions.Add(CType([Enum].Parse(GetType(ModLoaders), Info.Loader), ModLoaders), Info.LoaderVersion)
            Dim Entry = GameVersions().FirstOrDefault(Function(v) CStr(v("id")) = Info.Game)
            If Entry Is Nothing Then Throw New McpToolException("未找到游戏版本。", "UNKNOWN_GAME_VERSION")
            Dim Selected As McpComponents.Choice = Nothing
            If Info.Loader <> "" Then
                Selected = McpComponents.Catalog(New JObject From {{"gameVersion", Info.Game}, {"loader", Info.Loader}}, Token).
                    FirstOrDefault(Function(v) v.Version = Info.LoaderVersion)
                If Selected Is Nothing Then Throw New McpToolException("未找到包中指定的加载器版本。", "UNKNOWN_LOADER_VERSION")
            End If
            Dim Build As New McInstallRequest With {.NewInstanceName = Name, .InstanceFolder = Folder, .IsIntermediateOutput = True,
                .Components = New McComponents(Info.Game, Game.ModLoaderVersions), .MinecraftJson = CStr(Entry("url")),
                .ForgeEntry = Selected?.Forge, .NeoForgeEntry = Selected?.NeoForge, .LiteLoaderEntry = Selected?.LiteLoader}
            ModpackManager.RunStep(New LoaderCombo(Of String)("安装游戏和加载器", McInstallLoadersGet(Build)), Token, Folder, Owner, 0.8)
            Dim Trial = New McInstance(Folder).PrepareManagement(Token)
            If Trial.State = McInstance.McInstanceState.Error OrElse Not File.Exists(Folder & Name & ".jar") OrElse
                Not Configs.McInstallManifest.Get(Trial.Config).Components.IsEquivalentTo(Build.Components) Then
                Throw New IOException("临时实例游戏组件与包内记录不一致。")
            End If
            Return Trial
        End Function

        Private Iterator Function Values(Items As JToken) As IEnumerable(Of String)
            For Each Item In Items
                If Item.Type = JTokenType.String Then
                    Yield Item.ToString()
                ElseIf Item("rules") Is Nothing OrElse McJsonRuleCheck(Item("rules")) Then
                    If TypeOf Item("value") Is JArray Then
                        For Each Arg In Item("value")
                            Yield CStr(Arg)
                        Next
                    ElseIf Item("value") IsNot Nothing Then
                        Yield CStr(Item("value"))
                    End If
                End If
            Next
        End Function

        Private Function Launch(Trial As McInstance, Folder As String, Mode As String, Info As ModpackInfo,
                                Status As McpTasks.Record, Token As CancellationToken) As JObject
            Dim Profile = Trial.JsonObject
            If Profile("arguments")?("game") Is Nothing OrElse Profile("arguments")?("jvm") Is Nothing Then
                Throw New IOException("试启动需要现代 Minecraft 启动参数。")
            End If
            Dim Runtime = SelectOrDownloadJava(Trial, True, Token)
            If Runtime Is Nothing Then Throw New IOException("未找到可用 Java。")
            Dim Natives = Directory.CreateDirectory(Folder & "natives").FullName
            Dim Libraries = McLibListGet(Trial, True)
            Dim Classpath As New List(Of String)
            For Each Entry In Libraries
                Token.ThrowIfCancellationRequested()
                If Entry.IsNatives Then
                    Using Jar = ZipFile.OpenRead(Entry.LocalPath)
                        For Each Dll In Jar.Entries.Where(Function(e) e.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                            Dim FileName = Path.Combine(Natives, Dll.Name)
                            If Not File.Exists(FileName) AndAlso Dll.Name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 Then Dll.ExtractToFile(FileName)
                        Next
                    End Using
                Else
                    Classpath.Add(Entry.LocalPath)
                End If
            Next
            Dim Vars As New Dictionary(Of String, String) From {
                {"classpath_separator", ";"}, {"classpath", String.Join(";", Classpath)}, {"natives_directory", Natives},
                {"library_directory", McFolderSelected & "libraries"}, {"libraries_directory", McFolderSelected & "libraries"},
                {"launcher_name", "PCL"}, {"launcher_version", VersionBaseName}, {"version_name", Trial.Name}, {"version_type", "release"},
                {"primary_jar", Folder & Trial.Name & ".jar"}, {"game_directory", PathUtils.RemoveSlashSuffix(Folder)},
                {"assets_root", McFolderSelected & "assets"}, {"assets_index_name", McAssetsGetIndexName(Trial)}, {"user_properties", "{}"},
                {"auth_player_name", "PCLTest"}, {"auth_uuid", Guid.NewGuid().ToString("N")}, {"auth_access_token", "0"},
                {"auth_xuid", "0"}, {"clientid", "0"}, {"user_type", "legacy"}, {"resolution_width", "854"}, {"resolution_height", "480"}}
            Dim Args = Values(Profile("arguments")("jvm")).ToList()
            If Libraries.Any(Function(e) e.OriginalName = "org.lwjgl:lwjgl:3.4.1") Then Args.Add("-javaagent:" & LaunchUtils.ExtractPatch("Launch\LwjglUnsafeAgent.jar", PathPure.Value))
            If Libraries.Any(Function(e) If(e.OriginalName, "").StartsWith("org.lwjgl:lwjgl-freetype:", StringComparison.Ordinal)) Then
                Args.Add("-javaagent:" & LaunchUtils.ExtractPatch("Launch\FreetypeHintAgent.jar", PathPure.Value))
            End If
            Args.Add("-Xmx" & Math.Max(1024, Math.Min(6144, CLng(My.Computer.Info.AvailablePhysicalMemory / 2097152))) & "m")
            Args.Add(CStr(Profile("mainClass")))
            Args.AddRange(Values(Profile("arguments")("game")))
            For i = 0 To Args.Count - 1
                For Each Pair In Vars
                    Args(i) = Args(i).Replace("$" & "{" & Pair.Key & "}", Pair.Value)
                Next
            Next
            Return McpTrial.Launch(Runtime.JavaExePath, Folder, CStr(Profile("mainClass")), Args, Mode, Info, Token, Sub(Phase) Status.Stage = Phase)
        End Function
    End Module
End Namespace
