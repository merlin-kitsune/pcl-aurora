Namespace Mcp
    Friend Module McpTasks
        Friend Class Record
            Friend State As LoadState
            Friend PackStatus As ModpackProgress
            Friend Job As WeakReference(Of LoaderBase)
            Friend Report As JObject
            Friend ArtifactId As String
            Friend Output As String
            Friend Digest As String
            Friend Stage As String
            Friend Tool As String
            Friend Recipe As String
            Friend Inputs As JObject
            Friend Root As String
            Friend RetryOf As Integer
            Friend RetriedAs As Integer
            Friend Settled As Func(Of Boolean)
            Friend Failure As JObject
            Friend ReadOnly StopRequest As New CancellationTokenSource()
            Friend Cooperative As Boolean
            Friend Running As Integer
            Friend Committed As Boolean

            Friend Function CurrentState(Optional ByRef Active As LoaderBase = Nothing) As LoadState
                Dim Value = If(Job.TryGetTarget(Active), Active.State, State)
                If Committed AndAlso Value = LoadState.Canceled Then Return LoadState.Finished
                Return Value
            End Function

            Friend Function IsSettled() As Boolean
                Return Volatile.Read(Running) = 0 AndAlso (Settled Is Nothing OrElse Settled())
            End Function

            '被取消的组合任务可以先于子任务退出。保留清理期，直到工作线程释放文件和测试进程。
            Friend Sub Run(Worker As LoaderBase, Work As Action(Of CancellationToken))
                Interlocked.Increment(Running)
                Try
                    Using Linked = CancellationTokenSource.CreateLinkedTokenSource(Worker.CreateCancellationToken(), StopRequest.Token)
                        Linked.Token.ThrowIfCancellationRequested()
                        Work(Linked.Token)
                        Committed = True
                    End Using
                Finally
                    Interlocked.Decrement(Running)
                End Try
            End Sub
        End Class

        Private ReadOnly Recent As New ConcurrentDictionary(Of Integer, Record)
        Friend Sub Reset()
            Recent.Clear()
        End Sub

        Private Function Find(Id As Integer) As Record
            Dim Entry As Record = Nothing
            If Not Recent.TryGetValue(Id, Entry) Then Throw New McpToolException("找不到此任务，请使用本次服务返回的 taskId。", "UNKNOWN_TASK")
            Return Entry
        End Function

        Friend Function Submitted(Job As LoaderBase, Optional Entry As Record = Nothing) As JObject
            If Entry Is Nothing Then Entry = New Record
            Entry.Job = New WeakReference(Of LoaderBase)(Job)
            Entry.PackStatus = Job.PackStatus
            AddHandler Job.OnStateChangedUi, Sub(Sender, State, Previous)
                                                 Entry.State = Sender.State
                                                 If Sender.State = LoadState.Failed Then Entry.Failure = Describe(Sender.Error, Entry.Stage)
                                             End Sub
            Entry.State = Job.State
            If Job.State = LoadState.Failed Then Entry.Failure = Describe(Job.Error, Entry.Stage)
            Recent(Job.Uuid) = Entry
            For Each Key In Recent.Keys.OrderByDescending(Function(k) k).Skip(128)
                Dim Old As Record = Nothing
                If Recent.TryGetValue(Key, Old) AndAlso Old.CurrentState() >= LoadState.Finished AndAlso Old.IsSettled() Then Recent.TryRemove(Key, Nothing)
            Next
            Return JObject.FromObject(New With {.taskId = Job.Uuid, .state = "submitted"})
        End Function

        Friend Sub Remember(Result As JObject, Name As String, Args As JObject, Folder As String, Previous As Integer, Original As Record)
            If Result("taskId") Is Nothing Then Return
            Dim Entry = Find(CInt(Result("taskId")))
            Entry.Tool = If(Entry.Tool, Name)
            Entry.Inputs = If(Entry.Inputs, DirectCast(Args.DeepClone(), JObject))
            Entry.Root = Folder
            Entry.Stage = If(Entry.Stage, Name.Substring(4))
            If Previous > 0 Then
                Entry.RetryOf = Previous
                Original.RetriedAs = CInt(Result("taskId"))
                Result("retryOf") = Previous
            End If
        End Sub

        Private Function Describe(Problem As Exception, Stage As String) As JObject
            Dim Code = "TASK_FAILED", Message = "任务执行失败，请在 PCL 查看详情。", Retryable = False
            Dim Cause = Problem?.GetBaseException()
            If TypeOf Cause Is McpToolException Then
                Code = DirectCast(Cause, McpToolException).Code
                Message = Cause.Message
            ElseIf TypeOf Cause Is InvalidDataException OrElse TypeOf Cause Is JsonException Then
                Code = "INVALID_CONTENT" : Message = "文件格式、内容或摘要校验失败，请检查来源。"
            ElseIf TypeOf Cause Is UnauthorizedAccessException Then
                Code = "ACCESS_DENIED" : Message = "目录或文件不可写，请检查访问权限。"
            ElseIf TypeOf Cause Is TimeoutException OrElse TypeOf Cause Is System.Net.WebException OrElse
                   TypeOf Cause Is HttpRequestException Then
                Code = "DOWNLOAD_FAILED" : Message = "下载失败，请检查网络和平台可用性。" : Retryable = True
            ElseIf TypeOf Cause Is IOException Then
                Code = "IO_ERROR" : Message = "文件已变化、被占用或空间不足，请检查目标目录。" : Retryable = True
            ElseIf Stage = "download" Then
                Code = "DOWNLOAD_FAILED" : Message = "下载失败，请检查网络和平台可用性。" : Retryable = True
            End If
            If Stage = "restore" Then Retryable = False
            Return JObject.FromObject(New With {.code = Code, .message = Message, .retryable = Retryable})
        End Function

        Friend Function GetReport(Id As Integer) As JObject
            Dim Entry = Find(Id)
            Dim Job As LoaderBase = Nothing
            Dim State = Entry.CurrentState(Job)
            Dim Label = State.ToString().ToLowerInvariant()
            If State < LoadState.Finished OrElse Not Entry.IsSettled() OrElse (Entry.PackStatus IsNot Nothing AndAlso Not Entry.PackStatus.FinalPublished) Then
                If Entry.StopRequest.IsCancellationRequested OrElse State = LoadState.Canceled Then
                    Label = "canceling"
                ElseIf State >= LoadState.Finished Then
                    Label = "finishing"
                End If
            End If
            Dim Data = JObject.FromObject(New With {.taskId = Id, .state = Label, .tool = Entry.Tool,
                .progress = If(Label = "finished", 1.0, If(Job Is Nothing, 0.0, Math.Round(Job.Progress, 3))),
                .stage = Entry.Stage, .result = If(Label = "finished", Entry.Report, Nothing)})
            Entry.PackStatus?.AddReport(Data)
            If Label = "failed" Then Data("error") = If(Entry.Failure, Describe(Job?.Error, Entry.Stage))
            If Entry.RetryOf > 0 Then Data("retryOf") = Entry.RetryOf
            If Entry.RetriedAs > 0 Then Data("retriedAs") = Entry.RetriedAs
            Return Data
        End Function

        Friend Function Cancel(Id As Integer, Invocation As McpInvocation) As JObject
            Dim Entry = Find(Id)
            If Entry.Tool Is Nothing OrElse Entry.CurrentState() <> LoadState.Loading OrElse Entry.StopRequest.IsCancellationRequested Then
                Throw New McpToolException("任务未在运行或已请求取消。", "TASK_NOT_RUNNING")
            End If
            If Entry.Tool = "pcl_rollback" Then Throw New McpToolException("文件恢复过程中无法安全中断。", "COMMIT_IN_PROGRESS")
            Return McpActions.Confirm($"允许 Agent 取消任务 {Id}（{Entry.Tool}）吗？已提交的文件变更可能需要另行回滚。", Invocation,
                Function()
                    Dim Job As LoaderBase = Nothing
                    If Find(Id) IsNot Entry OrElse Entry.CurrentState(Job) <> LoadState.Loading OrElse Job Is Nothing OrElse Entry.Committed Then
                        Throw New McpToolException("任务已经结束。", "TASK_NOT_RUNNING")
                    End If
                    If Job.PackStatus IsNot Nothing AndAlso Not Job.PackStatus.TryRequestCancel() Then
                        Throw New McpToolException("任务正在提交或已请求取消。", "COMMIT_IN_PROGRESS")
                    End If
                    Entry.StopRequest.Cancel()
                    If Not Entry.Cooperative Then Job.Cancel()
                    Return GetReport(Id)
                End Function)
        End Function

        Friend Function Retry(Id As Integer) As Record
            Dim Entry = Find(Id)
            Dim Report = GetReport(Id)
            If Entry.Inputs Is Nothing OrElse Entry.RetriedAs > 0 OrElse Not {"canceled", "failed"}.Contains(CStr(Report("state"))) Then
                Throw New McpToolException("仅能重试已清理完毕且尚未重试的失败或取消任务。", "TASK_NOT_RETRYABLE")
            End If
            If Entry.Tool = "pcl_rollback" OrElse (Report("error") IsNot Nothing AndAlso Not CBool(Report("error")("retryable"))) Then
                Throw New McpToolException("请处理原始错误后重新提交操作。", "TASK_NOT_RETRYABLE")
            End If
            If Not PathUtils.IsSame(Entry.Root, McFolderSelected) Then Throw New McpToolException("游戏目录已切换，无法重试。", "TARGET_CHANGED")
            Return Entry
        End Function

        Friend Function Artifact(Id As String) As Record
            Dim Found = Recent.Values.FirstOrDefault(Function(r) r.ArtifactId = Id AndAlso r.CurrentState() = LoadState.Finished AndAlso r.IsSettled())
            If Found Is Nothing OrElse String.IsNullOrEmpty(Found.Digest) Then Throw New McpToolException("尚未导出成功或记录已过期。")
            Return Found
        End Function
    End Module
End Namespace
