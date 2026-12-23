Imports System.Windows.Threading

''' <summary>
''' 以输入优先级探测主线程响应。只记录固定阶段名、计数与耗时，不读取控件内容或用户路径。
''' </summary>
Friend NotInheritable Class UiDiagnostics
    Implements IDisposable

    Private Shared ReadOnly Active As New ConcurrentDictionary(Of UiDiagnostics, Byte)
    Private Shared Watch As System.Threading.Timer
    Private Shared Ui As Dispatcher
    Private Shared Busy As Integer
    Private Shared SentAt As Long
    Private Shared ReceivedAt As Long
    Private Shared NextReport As Long
    Private Shared Collections As Integer
    Private Shared LastPage As String = "启动"

    Public Shared Sub Start(Target As Dispatcher)
        If Watch IsNot Nothing Then Return
        Ui = Target
        Watch = New System.Threading.Timer(AddressOf Sample, Nothing, 250, 250)
        AddHandler Ui.ShutdownStarted, Sub() Watch.Dispose()
    End Sub

    Private Shared Sub Acknowledge()
        Dim Current = FrmMain?.PageCurrent
        If Current IsNot Nothing Then LastPage = If(FrmMain.PageRight?.GetType().Name, Current.Page.ToString())
        Interlocked.Exchange(ReceivedAt, GetTimeMs())
    End Sub

    Private Shared Sub Sample(State As Object)
        If Interlocked.Exchange(Busy, 1) <> 0 Then Return
        Try
            If Ui.HasShutdownStarted OrElse IsProgramEnding Then Return
            Dim NowMs = GetTimeMs()
            Dim Received = Interlocked.Read(ReceivedAt)
            If SentAt <> 0 Then
                Dim Delay = If(Received = 0, NowMs, Received) - SentAt
                If Delay >= NextReport OrElse (Received <> 0 AndAlso Delay >= 1000) Then
                    Dim Snapshot = Active.Keys
                    Dim Phases = Snapshot.OrderByDescending(Function(p) p.IsUi).ThenBy(Function(p) p.Started).Take(8).
                        Select(Function(Phase) $"{Phase.Label} {Math.Max(0L, NowMs - Phase.Started)}ms").ToArray()
                    Dim Status = If(Received = 0, "等待输入", "输入已恢复")
                    Logger.Warn($"[UI 卡顿] {Status} {Delay}ms，页面 {LastPage}，线程 {Ui.Thread.ThreadState}，Gen2 +{GC.CollectionCount(2) - Collections}，阶段数 {Snapshot.Count}，阶段 {If(Phases.Length = 0, "无", String.Join(" / ", Phases))}", LogBehavior.None)
                    NextReport = Delay + 5000
                End If
                If Received = 0 Then Return '始终只保留一个探针，避免卡住时积压回调
            End If
            Collections = GC.CollectionCount(2)
            NextReport = 1000
            SentAt = NowMs
            Interlocked.Exchange(ReceivedAt, 0)
            Ui.InvokeAsync(AddressOf Acknowledge, DispatcherPriority.Input)
        Catch ex As Exception
            '诊断本身不能影响启动器退出或在计时器线程抛出未处理异常。
            Debug.WriteLine(ex.Message)
        Finally
            Volatile.Write(Busy, 0)
        End Try
    End Sub

    Private ReadOnly Started As Long = GetTimeMs()
    Private ReadOnly Label As String
    Private ReadOnly IsUi As Boolean

    Private Sub New(Stage As String, Count As Integer)
        IsUi = Ui IsNot Nothing AndAlso Ui.CheckAccess()
        Label = If(IsUi, "UI ", "后台 ") & Stage & If(Count < 0, "", $" ({Count})")
        Active.TryAdd(Me, 0)
    End Sub

    Public Shared Function Track(Stage As String, Optional Count As Integer = -1) As IDisposable
        Return New UiDiagnostics(Stage, Count)
    End Function

    Public Sub Dispose() Implements IDisposable.Dispose
        Active.TryRemove(Me, Nothing)
        Dim Elapsed = GetTimeMs() - Started
        If Elapsed >= If(IsUi, 200, 1000) Then
            Logger.Info($"[性能] {Label} 耗时 {Elapsed}ms")
        End If
    End Sub
End Class
