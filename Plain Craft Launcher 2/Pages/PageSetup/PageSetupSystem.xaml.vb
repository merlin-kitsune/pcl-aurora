Imports PCL.Mcp

Public Class PageSetupSystem


    Private Sub PageSetupSystem_Loaded(sender As Object, e As RoutedEventArgs) Handles Me.Loaded

        '重复加载部分
        PanBack.ScrollToHome()
        RefreshMcp()

        '非重复加载部分
        Static IsLoaded As Boolean = False
        If IsLoaded Then Return
        IsLoaded = True

        AniControlEnabled += 1
        Reload()
        SliderLoad()
        AniControlEnabled -= 1

    End Sub
    Public Sub Reload()
        SettingService.RefreshSettings(Me)
        RefreshMcp()
    End Sub
    Public Sub Reset()
        Try
            ModMcp.Disable()
            SettingService.ResetSettings(Me)
            Logger.Info("已初始化启动器页设置")
            Hint("已初始化启动器页设置！", HintType.Green, False)
        Catch ex As Exception
            Logger.Error(ex, "初始化启动器页设置失败", LogBehavior.Alert)
        End Try
        Reload()
    End Sub

    'MCP 授权独立于可导入、导出的普通设置。程序刷新控件时不触发授权。
    Private Sub RefreshMcp()
        Dim Running = ModMcp.Server.Running
        CheckMcp.Checked = ModMcp.Server.Enabled
        LabMcpStatus.Text = ModMcp.Server.Status
        LabMcpAddress.Text = McpServer.Address
        CheckMcpActions.IsEnabled = Running
        CheckMcpActions.Checked = Running AndAlso ModMcp.Interactive
        BtnMcpJson.IsEnabled = Running
        BtnMcpKey.IsEnabled = Running
    End Sub

    Private Sub McpChange(Sender As Object, User As Boolean) Handles CheckMcp.Change, CheckMcpActions.Change
        If Not User Then Return
        If Sender Is CheckMcpActions Then
            ModMcp.Interactive = ModMcp.Server.Running AndAlso CheckMcpActions.Checked
        ElseIf CheckMcp.Checked Then
            ModMcp.Server.Enable()
            If Not ModMcp.Server.Running Then Hint(ModMcp.Server.Status, HintType.Red)
        Else
            ModMcp.Disable()
            If ModMcp.Server.Enabled Then Hint(ModMcp.Server.Status, HintType.Red)
        End If
        RefreshMcp()
    End Sub

    Private Declare Function OleFlushClipboard Lib "ole32.dll" () As Integer

    Private Sub McpCopy(Sender As Object, e As EventArgs) Handles BtnMcpAddress.Click, BtnMcpJson.Click, BtnMcpKey.Click, BtnMcpPrompt.Click
        Try
            Dim Value As String, Message As String
            If Sender Is BtnMcpPrompt Then
                Value = McpServer.ConfigPrompt
                Message = "已复制配置提示词，不包含密钥。"
            ElseIf Sender Is BtnMcpAddress Then
                Value = McpServer.Address
                Message = "已复制 MCP 访问地址！"
            Else
                Value = If(Sender Is BtnMcpKey, ModMcp.Server.Key, ModMcp.Server.ConfigJson)
                Message = If(Sender Is BtnMcpKey, "已复制密钥", "已复制含密钥的配置 JSON") & "，请勿分享。"
            End If
            '不使用会记录文本的剪贴板辅助方法。
            Dim Data As New System.Windows.DataObject()
            Data.SetText(Value)
            If Sender Is BtnMcpKey OrElse Sender Is BtnMcpJson Then
                Data.SetData("ExcludeClipboardContentFromMonitorProcessing", New MemoryStream(BitConverter.GetBytes(1)))
                Data.SetData("CanIncludeInClipboardHistory", New MemoryStream(BitConverter.GetBytes(0)))
                Data.SetData("CanUploadToCloudClipboard", New MemoryStream(BitConverter.GetBytes(0)))
            End If
            SetMcpClipboard(Data)
            Hint(Message, HintType.Green, False)
        Catch ex As Exception
            Logger.Warn($"MCP 复制失败：{ex.GetType().Name} (0x{ex.HResult:X8})", LogBehavior.None)
            Hint("复制失败，请检查服务状态和剪贴板。", HintType.Red)
            RefreshMcp()
        End Try
    End Sub

    '避免 WPF SetDataObject(Data, True) 在 OleFlushClipboard 被占用时同步阻塞 UI 线程约 1 秒并误报失败。
    Private Sub SetMcpClipboard(Data As System.Windows.DataObject)
        Dim LastError As Exception = Nothing
        For Attempt = 1 To 5
            Try
                System.Windows.Clipboard.SetDataObject(Data, False)
                LastError = Nothing
                Exit For
            Catch ex As Exception
                LastError = ex
                If Attempt < 5 Then Thread.Sleep(25)
            End Try
        Next
        If LastError IsNot Nothing Then Throw LastError
        Try
            If OleFlushClipboard() <> 0 Then
                Logger.Warn("MCP 剪贴板持久化暂未完成，将在稍后重试（不影响当前程序内粘贴）。", LogBehavior.None)
                RunInNewThread(
                Sub()
                    Thread.Sleep(150)
                    RunInUi(Sub()
                                Try
                                    OleFlushClipboard()
                                Catch
                                End Try
                            End Sub)
                End Sub, "MCP Clipboard Flush Retry", ThreadPriority.BelowNormal)
            End If
        Catch ex As Exception
            Logger.Warn($"MCP 剪贴板持久化异常：{ex.GetType().Name} (0x{ex.HResult:X8})", LogBehavior.None)
        End Try
    End Sub

    '滑动条
    Private Sub SliderLoad()
        SliderDownloadThread.GetHintText = Function(v) v + 1
        SliderDownloadSpeed.GetHintText =
        Function(v)
            Select Case v
                Case Is <= 14
                    Return (v + 1) * 0.1 & " M/s"
                Case Is <= 31
                    Return (v - 11) * 0.5 & " M/s"
                Case Is <= 41
                    Return (v - 21) & " M/s"
                Case Else
                    Return "无限制"
            End Select
        End Function
        SliderDebugAnim.GetHintText = Function(v) If(v > 29, "关闭", (v / 10 + 0.1) & "x")
    End Sub
    Private Sub SliderDownloadThread_PreviewChange(sender As Object, e As RouteEventArgs) Handles SliderDownloadThread.PreviewChange
        If SliderDownloadThread.Value < 100 Then Return
        If Not Settings.Get(Of Boolean)("HintDownloadThread") Then
            Settings.Set("HintDownloadThread", True)
            MyMsgBox("如果设置过多的下载线程，可能会导致下载时出现非常严重的卡顿。" & vbCrLf &
                     "一般设置 64 线程即可满足大多数下载需求，除非你知道你在干什么，否则不建议设置更多的线程数！", "警告", "我知道了", IsWarn:=True)
        End If
    End Sub

    '调试模式
    Private Sub CheckDebugMode_Change() Handles CheckDebugMode.Change
        If AniControlEnabled = 0 Then Hint("部分调试信息将在刷新或启动器重启后切换显示！",, False)
    End Sub

    '自动更新
    Private Sub ComboSystemActivity_SelectionChanged(sender As Object, e As SelectionChangedEventArgs) Handles ComboSystemActivity.SelectionChanged
        If AniControlEnabled <> 0 Then Return
        If ComboSystemActivity.SelectedIndex <> 2 Then Return
        If MyMsgBox("若选择此项，即使在将来出现严重问题时，你也无法获取相关通知。" & vbCrLf &
                    "例如，如果发现某个版本游戏存在严重 Bug，你可能就会因为无法得到通知而导致无法预知的后果。" & vbCrLf & vbCrLf &
                    "一般选择 仅在有重要通知时显示公告 就可以让你尽量不受打扰了。" & vbCrLf &
                    "除非你在制作服务器整合包，或时常手动更新启动器，否则极度不推荐选择此项！", "警告", "我知道我在做什么", "取消", IsWarn:=True) = 2 Then
            If e.RemovedItems.Count > 0 Then ComboSystemActivity.SelectedItem = e.RemovedItems(0)
        End If
    End Sub
    Private Sub ComboSystemUpdate_SelectionChanged(sender As Object, e As SelectionChangedEventArgs) Handles ComboSystemUpdate.SelectionChanged
        If AniControlEnabled <> 0 Then Return
        If ComboSystemUpdate.SelectedIndex <> 3 Then Return
        If MyMsgBox("若选择此项，即使在启动器将来出现严重问题时，你也无法获取更新并获得修复。" & vbCrLf &
                    "例如，如果官方修改了登录方式，从而导致现有启动器无法登录，你可能就会因为无法更新而无法开始游戏。" & vbCrLf & vbCrLf &
                    "一般选择 仅在有重大漏洞更新时显示提示 就可以让你尽量不受打扰了。" & vbCrLf &
                    "除非你在制作服务器整合包，或时常手动更新启动器，否则极度不推荐选择此项！", "警告", "我知道我在做什么", "取消", IsWarn:=True) = 2 Then
            If e.RemovedItems.Count > 0 Then ComboSystemUpdate.SelectedItem = e.RemovedItems(0)
        End If
    End Sub
    Private Sub BtnSystemUpdate_Click(sender As Object, e As EventArgs) Handles BtnSystemUpdate.Click
        UpdateCheckByButton()
    End Sub
    ''' <summary>
    ''' 启动器是否已经是最新版？
    ''' 若返回 Nothing，则代表无更新缓存文件或出错。
    ''' </summary>
    Public Shared Function IsLauncherNewest() As Boolean?
        Try
            '确认服务器公告是否正常
            Dim ServerContent As String = If(FileUtils.TryReadAsString(PathTemp & "Cache\Notice.cfg"), "")
            If ServerContent.Split("|").Count < 3 Then Return Nothing
            '确认是否为最新
            Return ServerContent.Split("|")(If(BuildType = BuildTypes.Release, 2, 1)) <= VersionCode
        Catch ex As Exception
            Logger.Error(ex, "确认启动器更新失败")
            Return Nothing
        End Try
    End Function

#Region "导出 / 导入设置"

    Private Sub BtnSystemSettingExp_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnSystemSettingExp.Click
        Hint("该功能尚在开发中！")
    End Sub
    Private Sub BtnSystemSettingImp_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnSystemSettingImp.Click
        Hint("该功能尚在开发中！")
    End Sub

#End Region

End Class
