'一个操作只登记一个根任务。保留已结束的下载组，按目标去重，在后台采样，避免渲染时遍历几千个资源。
Public NotInheritable Class ModpackProgress
    Friend Class Sample
        Public Stage As String = "准备整合包"
        Public Group As String = ""
        Public Completed As Long
        Public Total As Long
        Public Files As Integer
        Public Received As Long
        Public Expected As Long
        Public Finished As Integer
        Public Cached As Integer
        Public Retrying As Integer
        Public Speed As Long
        Public Unknown As Boolean
        Public Running As Boolean
        Public Overall As Double
        Public ReadOnly Property DownloadRatio As Double
            Get
                If Files = 0 OrElse Unknown Then Return -1
                If Finished = Files Then Return 1
                Return Math.Min(0.999, If(Expected > 0, Received / CDbl(Expected), Finished / CDbl(Files)))
            End Get
        End Property
        Public ReadOnly Property InstallRatio As Double
            Get
                Return If(Total > 0, Math.Min(1.0, Completed / CDbl(Total)), -1.0)
            End Get
        End Property
    End Class

    '取消和发布只能有一方先取得执行权，避免发布成功后任务卡仍显示已取消。
    Private Transition As Integer '0 可取消，1 已请求取消，2 正在提交
    Friend Property Installation As LoaderBase
    Friend ReadOnly Property CanCancel As Boolean
        Get
            Dim inner = Installation
            Return Volatile.Read(Transition) = 0 AndAlso (inner Is Nothing OrElse inner.State < LoadState.Finished)
        End Get
    End Property

    Friend Function TryRequestCancel() As Boolean
        Return CanCancel AndAlso Interlocked.CompareExchange(Transition, 1, 0) = 0
    End Function

    Friend Sub BeginCommit(token As CancellationToken)
        token.ThrowIfCancellationRequested()
        If Interlocked.CompareExchange(Transition, 2, 0) <> 0 Then Throw New OperationCanceledException()
        token.ThrowIfCancellationRequested()
    End Sub

    Private ReadOnly Gate As New Object()
    Private ReadOnly Transfers As New List(Of LoaderDownload)
    Private Steps As New List(Of LoaderBase)
    Private Caption As String = "准备整合包"
    Private LastStage As String = "准备整合包"

    '不记录路径、URL、平台响应正文或凭据，保留失败阶段和内部异常的抛出位置。
    Friend Sub LogFailure(problem As Exception)
        Dim stage As String
        SyncLock Gate
            stage = LastStage
        End SyncLock
        Dim chain As New List(Of String)
        While problem IsNot Nothing
            Dim method = problem.TargetSite
            chain.Add($"{problem.GetType().Name} (0x{problem.HResult:X8}) {method?.DeclaringType?.Name}.{method?.Name}")
            problem = problem.InnerException
        End While
        Logger.Info($"整合包更新在「{stage}」失败　" & String.Join(" → ", chain))
    End Sub
    Private Amount As Long
    Private Limit As Long
    Private Latest As New Sample
    Private Clock As Threading.Timer
    Private Published As Integer
    Private Direct As Boolean
    Private DirectDone As Long
    Private DirectSize As Long
    Private DirectFinished As Boolean
    Private DirectSpeed As Long
    Private DirectStart As Long
    Friend ReadOnly Property FinalPublished As Boolean
        Get
            Return Volatile.Read(Published) <> 0
        End Get
    End Property

    '308 直链回退接管同一原包，替换第一次失败的统计。
    Friend Sub DirectTransfer(done As Long, total As Long, finished As Boolean)
        SyncLock Gate
            If Not Direct Then Transfers.Clear()
            If Not Direct OrElse done = 0 Then DirectStart = Stopwatch.GetTimestamp()
            Direct = True
            DirectDone = done
            DirectSize = If(finished AndAlso total <= 0, done, total)
            DirectFinished = finished
            DirectSpeed = CLng(done / Math.Max(0.1, (Stopwatch.GetTimestamp() - DirectStart) / CDbl(Stopwatch.Frequency)))
        End SyncLock
    End Sub
    Friend Property Settled As Func(Of Boolean)
    Friend Property Source As ModpackSource
    Friend ReadOnly Property Pending As Boolean
        Get
            Dim completed = Settled
            Return completed IsNot Nothing AndAlso Not completed.Invoke()
        End Get
    End Property
    Friend ReadOnly Property Current As Sample
        Get
            Return Volatile.Read(Latest)
        End Get
    End Property

    Friend Sub Report(stage As String, Optional done As Long = 0, Optional total As Long = 0)
        SyncLock Gate
            Caption = stage
            If Not {"正在还原", "已恢复", "恢复受阻"}.Contains(stage) Then LastStage = stage
            Amount = done
            Limit = total
        End SyncLock
    End Sub

    Friend Shared Function DownloadGroup(name As String) As String
        Select Case name
            Case "下载整合包文件", "下载整合包"
                Return "原始整合包"
            Case "下载 Mod", "下载额外文件", "下载整合包资源", "下载变更资源"
                Return "包内资源"
            Case Else
                Return "游戏和加载器"
        End Select
    End Function

    Friend Sub Watch(loader As LoaderBase)
        Dim nodes As New List(Of LoaderBase)
        If GeneralUtils.IsGenericInstanceOf(loader, GetType(LoaderCombo(Of ))) Then
            LoaderCombo(Of String).GetLoaderList(loader, nodes, False)
        Else
            nodes.Add(loader)
        End If
        SyncLock Gate
            For Each transfer In nodes.OfType(Of LoaderDownload)()
                If Not Transfers.Contains(transfer) Then Transfers.Add(transfer)
            Next
            'RunStep 按顺序切换阶段，下载量累计，安装项仅统计当前阶段。
            Steps = nodes.Where(Function(stepper) Not TypeOf stepper Is LoaderDownload AndAlso
                Not GeneralUtils.IsGenericInstanceOf(stepper, GetType(LoaderCombo(Of )))).ToList()
        End SyncLock
    End Sub

    Friend Sub Attach(root As LoaderBase)
        root.PackStatus = Me
        SyncLock Gate
            Clock = New Threading.Timer(Sub() Poll(root), Nothing, Timeout.Infinite, Timeout.Infinite)
            Clock.Change(100, 160)
        End SyncLock
    End Sub

    Private Sampling As Integer
    Private Sub Poll(root As LoaderBase)
        If FinalPublished OrElse Interlocked.Exchange(Sampling, 1) <> 0 Then Return
        Dim final = root.State >= LoadState.Finished AndAlso Not Pending
        Try
            Dim jobs As LoaderDownload()
            Dim tasks As List(Of LoaderBase)
            Dim result As New Sample
            SyncLock Gate
                result.Stage = Caption
                result.Completed = Amount
                result.Total = Limit
                jobs = Transfers.ToArray()
                tasks = Steps
                If Direct Then
                    result.Files = 1
                    result.Received = DirectDone
                    result.Expected = Math.Max(DirectSize, 0L)
                    result.Unknown = DirectSize <= 0 AndAlso Not DirectFinished
                    result.Finished = If(DirectFinished, 1, 0)
                    If Not DirectFinished AndAlso Not final Then
                        result.Group = "原始整合包"
                        result.Speed = DirectSpeed
                        result.Running = True
                    End If
                End If
            End SyncLock
            Dim byPath As New Dictionary(Of String, (File As NetFile, Finished As Boolean, Active As Boolean))(StringComparer.OrdinalIgnoreCase)
            For Each job In jobs.Reverse()
                If job.State = LoadState.Waiting Then Continue For
                Dim active = job.State = LoadState.Loading
                If active Then
                    result.Running = True
                    If result.Group = "" Then result.Group = DownloadGroup(job.Name)
                    If job.FailCount > 0 Then result.Retrying += 1
                End If
                For Each file In job.Files
                    Dim finished = file.State = NetState.Finished OrElse job.State = LoadState.Finished
                    Dim later As (File As NetFile, Finished As Boolean, Active As Boolean) = Nothing
                    If byPath.TryGetValue(file.LocalPath, later) Then
                        '合并后会再次核验刚下载的库。缓存命中或尚未开始的复查不能抹去本次网络流量。
                        If Not finished OrElse file.IsCopy OrElse
                           (Not later.File.IsCopy AndAlso (later.Finished OrElse later.File.DownloadDone > 0)) Then Continue For
                    End If
                    byPath(file.LocalPath) = (file, finished, active)
                Next
            Next
            For Each item In byPath.Values
                Dim file = item.File
                Dim finished = item.Finished
                result.Files += 1
                If finished Then result.Finished += 1
                If file.IsCopy Then
                    If finished Then result.Cached += 1
                    Continue For
                End If
                Dim size = If(file.FileSize > 0, file.FileSize, If(file.Check?.ActualSize, -1L))
                Dim received = Math.Max(0L, file.DownloadDone)
                If size <= 0 AndAlso finished Then size = received
                If size <= 0 AndAlso Not finished Then result.Unknown = True
                result.Expected += Math.Max(0L, size)
                result.Received += If(size <= 0, received, If(finished, size, Math.Min(received, size)))
                If item.Active AndAlso Not finished AndAlso file.State = NetState.Downloading Then result.Speed += Math.Max(0L, file.Speed)
            Next
            Dim running = tasks.FirstOrDefault(Function(stepper) stepper.State = LoadState.Loading)
            If running IsNot Nothing Then
                result.Stage = running.Name
                result.Completed = tasks.Where(Function(stepper) stepper.State = LoadState.Finished).Count()
                result.Total = tasks.Count
            ElseIf result.Running AndAlso tasks.Count > 0 Then
                result.Stage = "等待下载完成"
                result.Completed = 0
                result.Total = 0
            End If
            If root.State = LoadState.Canceled OrElse root.State = LoadState.Failed Then
                '取消后 NetFile.Reset 会清空流量，保留上次实际采样，终态停止显示速度。
                Dim last = Current
                If last.Received > result.Received Then
                    result.Received = last.Received
                    result.Expected = last.Expected
                    result.Unknown = last.Unknown
                    result.Files = last.Files
                    result.Cached = last.Cached
                    result.Finished = last.Finished
                End If
                result.Speed = 0
                result.Running = False
            End If
            result.Overall = If(root.State < LoadState.Finished, Math.Min(0.999, root.Progress), Latest.Overall)
            If root.State = LoadState.Finished AndAlso final Then
                result.Stage = "安装完成"
                result.Completed = 1
                result.Total = 1
                result.Overall = 1
            End If
            Volatile.Write(Latest, result)
        Catch ex As Exception
            Logger.Info("整合包进度采样失败 " & ex.GetType().Name)
        Finally
            If final Then
                SyncLock Gate
                    Clock?.Dispose()
                    Clock = Nothing
                    Installation = Nothing
                    Transfers.Clear()
                    Steps.Clear()
                End SyncLock
                Volatile.Write(Published, 1)
            End If
            Interlocked.Exchange(Sampling, 0)
        End Try
    End Sub

    Friend Sub AddReport(data As JObject)
        Dim value = Current
        data("download") = JObject.FromObject(New With {.group = value.Group, .files = value.Files, .finished = value.Finished,
            .cached = value.Cached, .bytes = value.Received, .totalBytes = If(value.Unknown, CType(Nothing, Long?), value.Expected),
            .bytesPerSecond = value.Speed, .retryingGroups = value.Retrying})
        '加载器名称可能包含本地路径，协议只暴露稳定字段。
        data("installation") = JObject.FromObject(New With {.completed = value.Completed, .total = value.Total,
            .unit = If(value.Stage = "备份存档", "bytes", "items"), .restoring = value.Stage = "正在还原", .restored = value.Stage = "已恢复"})
        Select Case value.Stage
            Case "写入文件"
                data("installation")("phase") = "write"
            Case "校验文件"
                data("installation")("phase") = "verify"
        End Select
        If CStr(data("state")) <> "finished" Then data("progress") = Math.Round(value.Overall, 3)
    End Sub
End Class
