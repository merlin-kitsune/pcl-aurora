'下载任务只使用随机临时路径。最终写入路径来自检查过的本地文件，不采用网络返回的文件名。
Friend Class PackInstaller
    Private Shared ReadOnly Active As New ConcurrentDictionary(Of String, PackInstaller)(StringComparer.OrdinalIgnoreCase)
    Private Shared Closing As Boolean
    Private ReadOnly Settled As New TaskCompletionSource(Of Boolean)(TaskCreationOptions.RunContinuationsAsynchronously)
    Private ReadOnly InstancePath As String
    Private ReadOnly GameFolder As String
    Private ReadOnly OriginalFolder As String
    Private ReadOnly Folder As String
    Private ReadOnly Kind As ResourceTypes
    Private ReadOnly Changes As New List(Of Replacement)
    Private ReadOnly Gate As New Object
    Private ReadOnly Loader As LoaderCombo(Of Integer)
    Private Closed As Boolean

    Private Class Replacement
        Public Pack As LocalPack
        Public Download As NetFile
        Public Staged As String
        Public Backup As String
    End Class

    Friend Shared Function PendingOperation(Folder As String) As Task
        If Active.IsEmpty Then Return Nothing
        Dim Key = PackDirectory.Resolve(Folder)
        Dim Job As PackInstaller = Nothing
        If Key Is Nothing OrElse Not Active.TryGetValue(Key, Job) Then Return Nothing
        Return Job.Settled.Task
    End Function

    Friend Shared Function IsUpdating(Folder As String) As Boolean
        Return PendingOperation(Folder) IsNot Nothing
    End Function

    Friend Shared Function IsUpdatingInstance(Path As String) As Boolean
        If Active.IsEmpty Then Return False
        Dim Key = If(PackDirectory.Resolve(Path), Path)
        Return Active.Values.Any(Function(Job) PathUtils.IsSame(Job.InstancePath, Key))
    End Function

    Friend Shared Function IsUpdatingGame(Root As String) As Boolean
        If Active.IsEmpty Then Return False
        Dim Key = PackDirectory.Resolve(Root)
        Return Key Is Nothing OrElse Active.Values.Any(Function(Job) PathUtils.IsSame(Job.GameFolder, Key))
    End Function

    '启动与发起更新均在 UI 线程。多个非隔离实例共用同一目录，比较游戏进程实际使用的路径。
    Friend Shared Function IsGameInUse(Root As String) As Boolean
        Dim Key = PackDirectory.Resolve(Root)
        If Key Is Nothing Then Return True
        If McLaunchLoader.State = LoadState.Loading AndAlso McInstanceSelected IsNot Nothing AndAlso
           PathUtils.IsSame(PackDirectory.Resolve(McInstanceSelected.PathIndie), Key) Then Return True
        Return McWatcherList.Any(
            Function(Game) (Game.State = Watcher.MinecraftState.Loading OrElse Game.State = Watcher.MinecraftState.Running OrElse
                 (Game.State = Watcher.MinecraftState.Crashed AndAlso Not Game.GameProcess.HasExited)) AndAlso
                 PathUtils.IsSame(PackDirectory.Resolve(Game.GameProcess?.StartInfo.WorkingDirectory), Key))
    End Function

    Friend Shared ReadOnly Property HasActive As Boolean
        Get
            Return Not Active.IsEmpty
        End Get
    End Property

    '与 Start 一样在 UI 线程调用。下载管理移除任务之后，后台仍可能正在回滚。
    Friend Shared Function StopForExitAsync() As Task
        Closing = True
        Dim Jobs = Active.Values.ToArray()
        For Each Job In Jobs
            Job.Loader?.Cancel()
        Next
        Return Task.WhenAll(Jobs.Select(Function(Job) Job.Settled.Task))
    End Function

    Private Sub New(Instance As McInstance, Folder As String, Kind As ResourceTypes)
        InstancePath = PackDirectory.Resolve(Instance.PathVersion)
        Dim Root = Instance.PathIndie
        GameFolder = PackDirectory.Resolve(Root)
        OriginalFolder = PackFolder(Root, Kind)
        Me.Folder = PackDirectory.Resolve(Folder)
        If InstancePath Is Nothing OrElse GameFolder Is Nothing OrElse Me.Folder Is Nothing OrElse
           Not PathUtils.IsSame(Me.Folder, PackFolder(GameFolder, Kind)) Then Throw New IOException("无法确认资源目录，请重新检查。")
        Me.Kind = Kind
    End Sub

    '本地安装和删除也使用相同的物理目录锁，避免与下载替换、启动和退出交错。
    Friend Shared Async Function EditLocalAsync(Instance As McInstance, Location As String, Kind As ResourceTypes,
                                                Sources As String(), Removing As List(Of LocalPack)) As Task
        Dim Job As New PackInstaller(Instance, Location, Kind)
        Dim Key = PathUtils.ForCompare(Job.Folder)
        If Closing OrElse ModpackManager.BlocksWrite(Job.GameFolder) OrElse IsGameInUse(Job.GameFolder) OrElse Not Active.TryAdd(Key, Job) Then Throw New IOException("资源目录正在使用。")
        Try
            Await Task.Run(
            Sub()
                If Removing IsNot Nothing Then
                    For Each Pack In Removing
                        Job.CheckTarget()
                        If Not PathUtils.IsSame(Pack.File.DirectoryName, Job.Folder) OrElse Pack.Fingerprint Is Nothing OrElse
                           (IO.File.GetAttributes(Pack.File.FullName) And FileAttributes.ReparsePoint) <> 0 OrElse
                           CryptographyUtils.ComputeFileHash(Pack.File.FullName, CryptographyUtils.HashMethod.Sha1) <> Pack.Fingerprint.Sha1 Then
                            Throw New IOException($"文件已变更，请重新检查：{Pack.File.Name}")
                        End If
                        FileUtils.Delete(Pack.File.FullName, True)
                    Next
                    Return
                End If
                For Each Source In Sources
                    Job.CheckTarget()
                    If Not Path.GetExtension(Source).Equals(".zip", StringComparison.OrdinalIgnoreCase) Then Throw New InvalidDataException("请选择 ZIP 文件。")
                    Dim Destination = Path.Combine(Job.Folder, Path.GetFileName(Source))
                    If IO.File.Exists(Destination) Then Throw New IOException($"已存在同名文件：{Destination}")
                    Dim Temp = Path.Combine(Job.Folder, Guid.NewGuid().ToString("N") & ".pcltmp")
                    Try
                        IO.File.Copy(Source, Temp)
                        CheckPackArchive(Temp, Kind)
                        Job.CheckTarget()
                        IO.File.Move(Temp, Destination)
                    Finally
                        IO.File.Delete(Temp)
                    End Try
                Next
            End Sub)
        Finally
            Active.TryRemove(Key, Nothing)
            Job.Settled.TrySetResult(True)
        End Try
    End Function

    Public Sub New(Name As String, Folder As String, Kind As ResourceTypes, Instance As McInstance, Packs As List(Of LocalPack))
        Me.New(Instance, Folder, Kind)
        Dim Game = Instance.Version.VanillaName
        Dim Downloads As New List(Of NetFile)
        For Each Pack In Packs
            If Not PathUtils.IsSame(Me.Folder, Pack.File.DirectoryName) OrElse Pack.UpdateFile Is Nothing OrElse Pack.Fingerprint Is Nothing Then
                Throw New ArgumentException("无法确认更新目标，请重新检查。")
            End If
            Dim Id = Guid.NewGuid().ToString("N")
            Dim Temp = Path.Combine(PathTemp, "TaskTemp", "PackUpdates", Id & ".zip")
            Downloads.Add(Pack.UpdateFile.ToNetFile(Temp, ResourceVersion.DownloadReason.Update, Game))
            Changes.Add(New Replacement With {
                .Pack = Pack, .Download = Downloads.Last(), .Staged = Path.Combine(Me.Folder, Id & ".pcltmp"),
                .Backup = Pack.File.FullName & "." & Id & ".pclbak"})
        Next
        Loader = New LoaderCombo(Of Integer)(Name, {
            DirectCast(New LoaderTask(Of Integer, Integer)("准备资源更新", Sub() TryClearTaskTemp()) With {.Show = False}, LoaderBase),
            New LoaderDownload("下载新版资源", Downloads) With {.ProgressWeight = Packs.Count * 1.5},
            New LoaderTask(Of Integer, Integer)("校验并替换资源", AddressOf Install)})
    End Sub

    Friend Function Start(Completed As Action(Of LoadState, Exception)) As LoaderCombo(Of Integer)
        Dim Key = PathUtils.ForCompare(Folder)
        If ModpackManager.BlocksWrite(GameFolder) OrElse IsGameInUse(GameFolder) Then
            Hint("有游戏正在使用此目录，请先退出游戏再更新资源。", HintType.Red)
            Return Nothing
        End If
        If Closing OrElse Not Active.TryAdd(Key, Me) Then Return Nothing
        Dim Ending As Boolean
        AddHandler Loader.OnStateChangedUi,
            Async Sub(Sender, State, OldState)
                If State = LoadState.Loading OrElse State = LoadState.Waiting OrElse Ending Then Return
                Ending = True
                Dim Failure = Loader.Error
                Try
                    '取消时父任务先结束，等替换线程退出后才能清理临时文件和释放目录锁。
                    Await Task.Run(Sub() Finish(State = LoadState.Finished))
                Catch ex As Exception
                    Logger.Warn(ex, "还原资源文件失败")
                    Failure = ex
                    State = LoadState.Failed
                Finally
                    Active.TryRemove(Key, Nothing)
                    Settled.TrySetResult(True)
                End Try
                If Not Closing Then Completed(State, Failure)
            End Sub
        Try
            Loader.Start()
        Catch
            Active.TryRemove(Key, Nothing)
            Throw
        End Try
        Return Loader
    End Function

    Private Sub CheckTarget()
        CheckPackFolder(OriginalFolder)
        If Not PathUtils.IsSame(PackDirectory.Resolve(OriginalFolder), Folder) Then Throw New IOException("资源目录已变更，请重新检查。")
    End Sub

    Private Sub Install(Worker As LoaderTask(Of Integer, Integer))
        SyncLock Gate
            If Closed OrElse Worker.IsCanceled OrElse Loader.State <> LoadState.Loading Then Return
            CheckTarget()
            '跨盘时也先复制到目标目录。所有下载通过校验后才替换第一个旧文件。
            For Each Change In Changes
                If Worker.IsCanceled OrElse Loader.State <> LoadState.Loading Then Return
                IO.File.Copy(Change.Download.LocalPath, Change.Staged)
                Dim Check As New FileChecker With {.Hash = Change.Pack.UpdateFile.Hash, .ActualSize = Change.Pack.UpdateFile.Size}
                Dim Problem = Check.Check(Change.Staged)
                If Problem IsNot Nothing Then Throw New InvalidDataException(Problem)
                CheckPackArchive(Change.Staged, Kind)
            Next
            For Each Change In Changes
                Dim Target = Change.Pack.File.FullName
                CheckTarget()
                If (IO.File.GetAttributes(Target) And FileAttributes.ReparsePoint) <> 0 OrElse
                   CryptographyUtils.ComputeFileHash(Target, CryptographyUtils.HashMethod.Sha1) <> Change.Pack.Fingerprint.Sha1 Then
                    Throw New IOException($"检查后文件已改变，请重新检查：{Change.Pack.File.Name}")
                End If
                If Worker.IsCanceled OrElse Loader.State <> LoadState.Loading Then Return
                '沿用文件名，保留 options.txt、光影配置和 level.dat 中的引用及顺序。
                IO.File.Replace(Change.Staged, Target, Change.Backup)
                '原文件在校验和 Replace 之间仍可能被其他程序修改，此时按实际换下的文件回滚。
                If CryptographyUtils.ComputeFileHash(Change.Backup, CryptographyUtils.HashMethod.Sha1) <> Change.Pack.Fingerprint.Sha1 Then
                    Throw New IOException($"替换时文件已改变，请重新检查：{Change.Pack.File.Name}")
                End If
            Next
        End SyncLock
    End Sub

    Private Sub Finish(Success As Boolean)
        SyncLock Gate
            Closed = True
            Dim Problems As New List(Of Exception)
            For Each Change In Changes.AsEnumerable().Reverse()
                Try
                    If IO.File.Exists(Change.Backup) Then
                        If Success Then
                            FileUtils.Delete(Change.Backup, True)
                        Else
                            Dim Target = Change.Pack.File.FullName
                            If Not IO.File.Exists(Target) Then
                                IO.File.Move(Change.Backup, Target)
                            Else
                                If CryptographyUtils.ComputeFileHash(Target, CryptographyUtils.HashMethod.Sha1) <> Change.Pack.UpdateFile.Hash Then
                                    Throw New IOException("更新过程中目标文件又被修改。")
                                End If
                                IO.File.Replace(Change.Backup, Target, Nothing)
                            End If
                        End If
                    End If
                Catch ex As Exception
                    If Success Then
                        Logger.Warn(ex, $"清理旧版资源失败：{Change.Backup}")
                    Else
                        Problems.Add(New IOException($"请从备份手动恢复：{Change.Backup}", ex))
                    End If
                Finally
                    Try
                        IO.File.Delete(Change.Staged)
                    Catch ex As Exception
                        Logger.Warn(ex, $"清理暂存资源失败：{Change.Staged}")
                    End Try
                    Try
                        Change.Download.DiscardTemporaryOutput()
                    Catch ex As Exception
                        Logger.Warn(ex, "清理资源更新临时文件失败")
                    End Try
                End Try
            Next
            If Problems.Count > 0 Then Throw New AggregateException(Problems)
        End SyncLock
    End Sub
End Class
