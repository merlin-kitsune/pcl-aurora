Public Class MyMsgPack
    Friend Class Request
        Public Plan As ModpackPlan
        Public Recalculate As Func(Of ModpackPlan, CancellationToken, ModpackPlan)
        Public Reviewing As Task(Of ModpackPlan)
        Public InstanceName As String
        Public BackupFolder As String
        Public RetryBackup As Boolean
        Public Revised As Boolean
        Public Token As CancellationToken
        Public ReadOnly Answer As New TaskCompletionSource(Of Boolean)(TaskCreationOptions.RunContinuationsAsynchronously)
        Public View As MyMsgPack
    End Class

    '只在工作线程等待。任务在排队、最小化或已经显示时取消，均不能继续写入。
    Friend Shared Sub Choose(data As Request)
        data.Token.ThrowIfCancellationRequested()
        WaitingMyMsgBox.Enqueue(New MyMsgBoxConverter With {.Type = MyMsgBoxType.Pack, .Content = data})
        Using registration = data.Token.Register(Sub()
            data.Answer.TrySetCanceled()
            RunInUi(Sub() data.View?.CloseView())
        End Sub)
            Try
                data.Answer.Task.GetAwaiter().GetResult()
            Finally
                'LoaderTask 取消时还会中断工作线程。退出前必须等重算释放文件，不能在 UI 上等待。
                Do
                    Try
                        Dim active As Task
                        SyncLock data
                            active = data.Reviewing
                        End SyncLock
                        If active IsNot Nothing Then active.Wait()
                        Exit Do
                    Catch ex As ThreadInterruptedException
                        '中断可能落在取任务或等待的任一处，重新检查实际完成状态。
                        Continue Do
                    Catch ex As AggregateException
                        '重算已退出，弹窗的 Answer 负责传递失败或取消结果。
                        Exit Do
                    End Try
                Loop
            End Try
        End Using
    End Sub

    Friend Shared Sub ShowRequest(data As Request)
        If data.Answer.Task.IsCompleted Then Return
        Try
            data.View = New MyMsgPack(data)
            FrmMain.PanMsg.Children.Add(data.View)
            FrmMain.PanMsg.Background = New SolidColorBrush(Color.FromArgb(90, 0, 0, 0))
        Catch ex As Exception
            data.Answer.TrySetException(ex)
        End Try
    End Sub

    Private ReadOnly Model As Request
    Private ReadOnly MeasureStop As CancellationTokenSource
    Private Size As String = "正在统计"
    Private Busy As Boolean
    Private HasSaves As Boolean
    Private Measuring As Boolean
    Private ReadOnly Categories As New List(Of Integer)
    Private Class Row
        Public Property Path As String
        Public Property Reason As String
        Public Property Choice As ModpackChoice
        Public ReadOnly Property CanChoose As Visibility
            Get
                Return If(Choice Is Nothing, Visibility.Collapsed, Visibility.Visible)
            End Get
        End Property
    End Class

    Friend Sub New(data As Request)
        Model = data
        MeasureStop = CancellationTokenSource.CreateLinkedTokenSource(data.Token)
        InitializeComponent()
        If data.RetryBackup Then
            TitleText.Text = "存档备份失败，尚未写入更新"
        ElseIf data.Revised Then
            TitleText.Text = "核验后差异有变化，已保留原选择"
        End If
        If String.IsNullOrEmpty(data.BackupFolder) Then data.BackupFolder = ModpackBackup.DefaultFolder(data.Plan.Root)
        RefreshPlan()
    End Sub

    Private Async Sub MeasureWorlds()
        Dim token = MeasureStop.Token
        Dim root = Model.Plan.Root
        Try
            Dim bytes = Await Task.Run(Function() ModpackBackup.Measure(root, token), token)
            Size = ModpackManager.Volume(bytes)
        Catch ex As Exception
            Size = "无法统计，请检查权限"
        End Try
        If Not token.IsCancellationRequested Then DisplayFolder()
    End Sub

    Private Sub DisplayFolder()
        Dim path = Model.BackupFolder
        If path.Length > 42 Then path = path.Substring(0, 3) & "…" & path.Substring(path.Length - 38)
        Folder.Text = $"存档备份（{Size}）　{path}"
        Folder.ToolTip = Model.BackupFolder
    End Sub

    Private Sub RefreshPlan()
        Dim plan = Model.Plan
        Summary.Text = ModpackManager.Describe(plan, Model.InstanceName)
        Risk.Text = If(plan.HighRisk, "更新可能导致游戏崩溃、物品丢失或旧存档无法打开。还原文件无法撤销存档变化。" &
                       vbCrLf & String.Join("、", plan.Risks), "")
        If Model.RetryBackup Then Risk.Text = "请检查目录、磁盘空间和占用。可更换目录后重试，或仅本次跳过。" & vbCrLf & Risk.Text
        HasSaves = Model.RetryBackup OrElse plan.OfferWorldBackup
        If HasSaves AndAlso Not Measuring Then
            Measuring = True
            MeasureWorlds()
        End If
        Worlds.Visibility = If(HasSaves, Visibility.Visible, Visibility.Collapsed)
        DisplayFolder()
        Groups.Items.Clear()
        Categories.Clear()
        If Not Model.RetryBackup Then
            For Each optionalFile In {False, True}
                Dim count = plan.Choices.Where(Function(c) c.IsOptional = optionalFile).Count()
                If count = 0 Then Continue For
                Groups.Items.Add(If(optionalFile, "可选文件", "覆盖冲突") & $"（{count}）")
                Categories.Add(If(optionalFile, 1, 0))
            Next
        End If
        Categories.Add(2)
        Groups.Items.Add($"更新明细（{plan.Rows.Count}）")
        Dim fresh = plan.Choices.FirstOrDefault(Function(c) c.NewlyDetected)
        Groups.SelectedIndex = If(Model.RetryBackup OrElse fresh Is Nothing, 0, Categories.IndexOf(If(fresh.IsOptional, 1, 0)))
        UpdateActions()
    End Sub

    Private Sub Filter() Handles Groups.SelectionChanged, Search.TextChanged
        If Groups Is Nothing OrElse Groups.SelectedIndex < 0 OrElse Items Is Nothing Then Return
        Dim group = Categories(Groups.SelectedIndex)
        Placeholder.Visibility = If(Search.Text = "", Visibility.Visible, Visibility.Collapsed)
        Dim rows As IEnumerable(Of Row)
        If group = 2 Then
            rows = Model.Plan.Rows.Select(Function(r) New Row With {.Path = r.Path, .Reason = r.Status})
        Else
            rows = Model.Plan.Choices.Where(Function(c) c.IsOptional = (group = 1)).OrderByDescending(Function(c) c.NewlyDetected).
                Select(Function(c) New Row With {.Path = c.Path, .Reason = If(c.NewlyDetected, "新增 · ", "") & c.Reason, .Choice = c})
        End If
        Items.ItemsSource = rows.Where(Function(r) r.Path.IndexOf(Search.Text, StringComparison.OrdinalIgnoreCase) >= 0).ToList()
        SelectGroup.Text = If(group = 1, "全部安装", "全部采用新版")
        SelectGroup.Visibility = If(group = 2, Visibility.Collapsed, Visibility.Visible)
        SkipGroup.Visibility = SelectGroup.Visibility
        SkipAll.Visibility = If(Categories.Count > 1, Visibility.Visible, Visibility.Collapsed)
    End Sub

    Private Sub ToggleChoice(sender As Object, e As RoutedEventArgs)
        Dim button = DirectCast(sender, RadioButton)
        DirectCast(button.DataContext, Row).Choice.Selected = button.Tag IsNot Nothing
        UpdateActions()
    End Sub

    Private Sub Batch(sender As Object, e As EventArgs) Handles SelectGroup.Click, SkipGroup.Click, SkipAll.Click
        If Model.RetryBackup OrElse Busy OrElse Groups.SelectedIndex < 0 Then Return
        Dim optionalFile = Categories(Groups.SelectedIndex) = 1
        For Each item In Model.Plan.Choices
            If sender Is SkipAll OrElse item.IsOptional = optionalFile Then item.Selected = (sender Is SelectGroup)
        Next
        Items.Items.Refresh()
        UpdateActions()
    End Sub

    Private Sub UpdateActions()
        Dim plan = Model.Plan
        Dim dirty = plan.ChoicesChanged
        Status.Text = If(dirty, "选择已更改，请重新计算下载量与风险。", "")
        If Categories.Count > 1 Then
            Dim count = plan.Choices.Where(Function(c) c.Selected).Count()
            Status.Text &= $"已选 {count} 项，跳过 {plan.Choices.Count - count} 项。未勾选将保留本地状态。"
        End If
        If Model.Plan.Downloads.Any(Function(f) f.Category = "模组") Then Status.Text &= " 将先下载并核对 Mod 身份，差异变化时再次确认。"
        Accept.Text = If(dirty, "重新计算", If(Model.RetryBackup, "重试备份并更新", If(HasSaves, "备份存档并更新",
                      If(plan.HighRisk, "我已了解风险，继续更新", "确认更新"))))
        SkipWorlds.Visibility = If(HasSaves AndAlso Not dirty, Visibility.Visible, Visibility.Collapsed)
    End Sub

    Private Sub ChangeFolder() Handles Browse.Click
        Dim selected = Dialogs.SelectFolder("选择存档备份目录", False, Nothing, logPaths:=False).FirstOrDefault()
        If String.IsNullOrWhiteSpace(selected) Then Return
        If ModpackManager.IsTemporaryBackupFolder(selected) Then
            Hint("启动器可能自动清理这个临时目录，请选择其他备份目录。", HintType.Red)
            Return
        End If
        Model.BackupFolder = selected
        DisplayFolder()
    End Sub

    Private Sub ResetFolder() Handles DefaultPath.Click
        Model.BackupFolder = ModpackBackup.DefaultFolder(Model.Plan.Root)
        DisplayFolder()
    End Sub

    Private Async Sub Proceed(sender As Object, e As EventArgs) Handles Accept.Click, SkipWorlds.Click
        If Busy OrElse Model.Answer.Task.IsCompleted Then Return
        If Model.Plan.ChoicesChanged Then
            Busy = True
            Items.IsEnabled = False
            SelectGroup.IsEnabled = False
            SkipGroup.IsEnabled = False
            SkipAll.IsEnabled = False
            Status.Text = "正在复核本地状态和选择…"
            Try
                SyncLock Model
                    If Model.Answer.Task.IsCompleted Then Return
                    Dim token = MeasureStop.Token
                    Dim current = Model.Plan
                    Model.Reviewing = Task.Run(Function() Model.Recalculate(current, token), token)
                End SyncLock
                Dim nextPlan = Await Model.Reviewing
                If Model.Answer.Task.IsCompleted Then Return
                Model.Plan = nextPlan
                Search.Text = ""
                RefreshPlan()
            Catch ex As Exception
                Model.Answer.TrySetException(ex)
                CloseView()
            Finally
                Busy = False
                Items.IsEnabled = True
                SelectGroup.IsEnabled = True
                SkipGroup.IsEnabled = True
                SkipAll.IsEnabled = True
            End Try
            Return
        End If
        If sender Is SkipWorlds Then
            Model.BackupFolder = ""
        ElseIf Not HasSaves Then
            Model.BackupFolder = Nothing
        End If
        CloseView()
        Model.Answer.TrySetResult(True)
    End Sub

    Friend Sub Cancel() Handles Dismiss.Click
        CloseView()
        Model.Answer.TrySetCanceled()
    End Sub

    Private Sub CloseView()
        If Model.View Is Nothing Then Return
        Model.View = Nothing
        MeasureStop.Cancel()
        MeasureStop.Dispose()
        FrmMain.PanMsg.Children.Remove(Me)
        FrmMain.PanMsg.Background = Brushes.Transparent
    End Sub
End Class
