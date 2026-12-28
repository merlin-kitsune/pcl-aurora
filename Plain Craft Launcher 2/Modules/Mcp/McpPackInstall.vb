Namespace Mcp
    Friend Module McpPackInstall
        Private ReadOnly Busy As New SemaphoreSlim(1)
        Private ReadOnly Closing As New CancellationTokenSource()

        Friend Async Function StopForExitAsync() As Task
            Closing.Cancel()
            Await Busy.WaitAsync()
            Busy.Release()
        End Function

        Private Function Destination(Root As String, Name As String) As String
            Dim VersionsFolder = Path.Combine(Root, "versions")
            Dim Target = Path.Combine(VersionsFolder, Name)
            If Not PathUtils.IsSame(McFolderSelected, Root) OrElse Not Directory.Exists(Root) OrElse
               (Directory.Exists(VersionsFolder) AndAlso (File.GetAttributes(VersionsFolder) And FileAttributes.ReparsePoint) <> 0) OrElse
               New ValidateFolderName(VersionsFolder).Validate(Name) <> "" OrElse File.Exists(Target) OrElse Directory.Exists(Target) Then
                Throw New McpToolException("游戏目录已变化、实例名无效或同名实例已存在。", "TARGET_UNAVAILABLE")
            End If
            Return Target
        End Function

        Friend Function Start(Args As JObject, Invocation As McpInvocation) As JObject
            If RestrictMcDownload Then Throw New McpToolException("当前无法安装游戏。")
            Dim Root = McFolderSelected, Name = CStr(Args("instanceName")), Platform = CStr(Args("platform"))
            Destination(Root, Name)
            Dim Release As ResourceVersion = Nothing, Source As ModpackSource = Nothing
            Dim Description = "下一步由你选择的本地 CurseForge 或 Modrinth 整合包"
            If Platform <> "local" Then
                Release = McpActions.ResolveRelease(Args, Invocation)
                If Release.ResourceType <> ResourceTypes.ModPack OrElse Release.AmbiguousFile OrElse
                   Release.PlatformProjectId <> CStr(Args("projectId")) OrElse
                   Not {".zip", ".mrpack"}.Contains(Path.GetExtension(Release.FileName).ToLowerInvariant()) Then
                    Throw New McpToolException("无法确认这是指定项目的整合包。", "INVALID_RELEASE")
                End If
                Source = New ModpackSource With {.Platform = Platform, .Project = Release.PlatformProjectId, .Release = Release.Id,
                    .Version = If(Release.Version, Release.Display)}
                Description = $"{Platform} 整合包 {Source.Project} / {Source.Release}（{Release.FileName}）"
            End If
            Dim Include = Args.Value(Of Boolean)("includeOptional")
            Dim Prompt = $"允许 Agent 将{Description}安装到新隔离实例「{Name}」吗？" & vbCrLf &
                If(Include, "包含可选文件。", "跳过可选文件。") & "将下载清单中的资源并安装游戏及加载器。第三方安装器可能运行代码，请只安装可信整合包。"
            Return McpActions.Confirm(Prompt, Invocation,
                Function()
                    Dim Archive As String = Nothing
                    If Source Is Nothing Then
                        Archive = ModpackManager.SelectFile()
                        McpActions.Guard(Invocation.Token)
                        If String.IsNullOrEmpty(Archive) Then Throw New McpToolException("玩家取消了选择。", "USER_CANCELED")
                    End If
                    Destination(Root, Name)
                    Dim Entry As New McpTasks.Record With {.Stage = "prepare", .Cooperative = True}
                    Dim Stepper As New LoaderTask(Of Integer, Integer)("安装整合包文件",
                        Sub(Worker)
                            Entry.Run(Worker, Sub(Token)
                                Using Linked = CancellationTokenSource.CreateLinkedTokenSource(Token, Closing.Token)
                                    Install(Root, Name, Archive, Release, Source, Include, Entry, Worker, Linked.Token)
                                End Using
                            End Sub)
                        End Sub)
                    Dim Job As New LoaderCombo(Of Integer)("整合包安装：" & Name, {DirectCast(Stepper, LoaderBase)}) With {.OnStateChanged = AddressOf LoaderStateChangedHintOnly}
                    Invocation.CheckConnection()
                    Stepper.PackStatus = New ModpackProgress With {.Settled = Function() Entry.IsSettled(), .Source = Source}
                    Job.Start(1)
                    Stepper.PackStatus.Attach(Job)
                    LoaderTaskbarAdd(Job)
                    Dim Result = McpTasks.Submitted(Job, Entry)
                    Result("instanceName") = Name
                    Return Result
                End Function)
        End Function

        Private Sub Install(Root As String, Name As String, Archive As String, Release As ResourceVersion, Source As ModpackSource,
                            Include As Boolean, Entry As McpTasks.Record, Worker As LoaderBase, Token As CancellationToken)
            Token.ThrowIfCancellationRequested()
            If Not Busy.Wait(0) Then Throw New IOException("已有整合包安装正在执行。")
            Dim Unlock As Action = Nothing
            Dim Stage As String = Nothing
            Try
                Token.ThrowIfCancellationRequested()
                Dim Target = Destination(Root, Name)
                Unlock = ModpackManager.ReserveInstallation(Target)
                If Unlock Is Nothing Then Throw New IOException("目标实例正在使用。")
                Dim Temp = RequestTaskTempFolder()
                If Release IsNot Nothing Then
                    Entry.Stage = "download"
                    Archive = Temp & "pack" & Path.GetExtension(Release.FileName)
                    Dim Download = Release.ToNetFile(Archive, ResourceVersion.DownloadReason.Standalone)
                    ModpackManager.RunStep(New LoaderDownload("下载整合包", {Download}), Token, Owner:=Worker, UntilProgress:=0.15)
                End If
                Worker.PackStatus.Report("解析整合包")
                Entry.Stage = "manifest"
                Dim Info = ModpackArchive.Read(Archive, AddressOf ModpackManager.ResolvePackFiles, Source, Token)
                If Source IsNot Nothing AndAlso Source.Platform <> Info.Format Then Throw New InvalidDataException("整合包来源与格式不符。")
                McpPackFiles.SelectFiles(Info, Include)
                Worker.Progress = 0.15
                Dim Paths As New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase)
                Dim Files As New List(Of NetFile)
                For Each Item In Info.Files.Where(Function(f) f.Selected AndAlso f.Entry Is Nothing)
                    Token.ThrowIfCancellationRequested()
                    Dim Urls = Item.Urls.Where(AddressOf McpActions.AllowedUrl).Distinct().ToList()
                    If Urls.Count = 0 Then Throw New McpToolException("清单文件缺少受支持的平台地址。", "UNSUPPORTED_SOURCE")
                    Dim Dest = Temp & Guid.NewGuid().ToString("N") & ".part"
                    Paths.Add(Item.Path, Dest)
                    Files.Add(New NetFile(Urls, Dest, New FileChecker With {.Hash = Item.Hash}, True))
                Next
                Entry.Stage = "download"
                Worker.PackStatus.Report("等待资源下载")
                If Files.Count > 0 Then ModpackManager.RunStep(New LoaderDownload("下载整合包资源", Files), Token, Owner:=Worker, UntilProgress:=0.5)
                Worker.Progress = 0.5
                Entry.Stage = "install"
                Token.ThrowIfCancellationRequested()
                Destination(Root, Name)
                Dim Temporary = Path.Combine(Root, ".pcl-install-" & Guid.NewGuid().ToString("N"))
                If Directory.Exists(Temporary) Then Throw New IOException("安装目录已存在。")
                Stage = Directory.CreateDirectory(Temporary).FullName
                Dim Folder = Directory.CreateDirectory(Path.Combine(Stage, "versions", Name)).FullName & Path.DirectorySeparatorChar
                Worker.PackStatus.Report("准备游戏和加载器")
                McpPackTest.InstallGame(Info, Folder, Name, Token, Worker)
                Worker.Progress = 0.8
                Entry.Stage = "verify"
                McpPackFiles.Populate(Info, Archive, Folder, Paths, Token,
                    Sub(stageName, done, total) Worker.PackStatus.Report(stageName, done, total))
                Dim Ini = Path.Combine(Folder, "PCL", "Setup.ini")
                WriteIni(Ini, "VersionArgumentIndie", 1)
                WriteIni(Ini, "VersionArgumentIndieV2", True)
                IniClearCache(Ini)
                If ReadIni(Ini, "VersionArgumentIndie") <> "1" OrElse Not CBool(ReadIni(Ini, "VersionArgumentIndieV2", "False")) Then
                    Throw New IOException("未能完成版本隔离。")
                End If
                File.Delete(Path.Combine(Folder, ".pclignore"))
                Entry.Stage = "publish"
                Worker.PackStatus.Report("提交安装记录")
                Dim Result = JObject.FromObject(New With {.instanceName = Name, .instanceId = McpServer.InstanceId(Target & Path.DirectorySeparatorChar),
                    .minecraft = Info.Game, .loader = Info.Loader, .loaderVersion = Info.LoaderVersion, .format = Info.Format,
                    .files = Info.Files.Where(Function(f) f.Selected).Count(), .tracked = Source IsNot Nothing})
                RunInUiWait(Sub()
                    Destination(Root, Name)
                    Directory.CreateDirectory(Path.GetDirectoryName(Target))
                    Token.ThrowIfCancellationRequested()
                    Worker.PackStatus.BeginCommit(Token)
                    Directory.Move(Folder.TrimEnd(Path.DirectorySeparatorChar), Target)
                    Entry.Committed = True
                    Entry.Report = Result
                End Sub)
            Finally
                Try
                    If Stage IsNot Nothing Then McpPackFiles.ClearStage(Stage)
                Catch ex As Exception
                    Logger.Warn(ex, "清理整合包暂存目录失败")
                Finally
                    Unlock?.Invoke()
                    Busy.Release()
                End Try
            End Try
            Entry.Stage = "complete"
            RunInUi(Sub()
                If IsProgramEnding OrElse Not PathUtils.IsSame(McFolderSelected, Root) Then Return
                WriteIni(Path.Combine(Root, "PCL.ini"), "InstanceCache", "")
                LoaderFolderRun(McInstanceListLoader, Root, LoaderFolderRunType.ForceRun, MaxDepth:=1, ExtraPath:="versions\")
            End Sub)
        End Sub
    End Module
End Namespace
