Public Class PageOtherTest

    Public Shared Sub StartCustomDownload(Url As String, FileName As String, Optional Folder As String = Nothing)
        Hint("为便于维护，开源内容中不包含百宝箱功能……")
    End Sub
    Public Shared Sub Jrrp()
        Hint("为便于维护，开源内容中不包含百宝箱功能……")
    End Sub
    Public Shared Sub RubbishClear()
        Hint("为便于维护，开源内容中不包含百宝箱功能……")
    End Sub
    Public Shared Sub MemoryOptimize(ShowHint As Boolean)
        Try
            Dim Result = MemoryOptimizer.Optimize(CancellationToken.None)
            Logger.Info(Result.ToString())
            If ShowHint Then
                If Result.Trimmed = 0 Then
                    Hint("没有可以整理工作集的进程", HintType.Red)
                Else
                    Hint($"内存优化完成，工作集合计减少约 {Result.WorkingSetKiB \ 1024} MiB", HintType.Green)
                End If
            End If
        Catch ex As Exception
            ex.ThrowIfCanceled()
            Logger.Warn(ex, "内存优化失败")
            If ShowHint Then Hint("内存优化失败，" & ex.Message, HintType.Red)
        End Try
    End Sub
    Public Shared Function GetRandomCave() As String
        Return "为便于维护，开源内容中不包含百宝箱功能……"
    End Function
    Public Shared Function GetRandomHint() As String
        Return "为便于维护，开源内容中不包含百宝箱功能……"
    End Function
    Public Shared Function GetRandomPresetHint() As String
        Return "为便于维护，开源内容中不包含百宝箱功能……"
    End Function

End Class
