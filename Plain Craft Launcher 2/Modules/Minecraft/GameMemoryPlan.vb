''' <summary>
''' 一次内存分配的快照。设置预览和启动使用同一套规则，游戏启动后不再重算本次的堆上限。
''' </summary>
Friend NotInheritable Class GameMemoryPlan
    Public ReadOnly SizeGiB As Double
    Public ReadOnly SizeMiB As Integer
    Public ReadOnly AvailableMiB As Long
    Public ReadOnly Mode As String
    Public ReadOnly ModCount As Integer?
    Public ReadOnly ModCountIncomplete As Boolean

    Public Shared Function ShouldOptimize(Instance As McInstance, Exporting As Boolean) As Boolean
        If Exporting Then Return False
        Select Case Settings.Get(Of Integer)("VersionRamOptimize", Instance:=Instance)
            Case 0
                Return Settings.Get(Of Boolean)("LaunchArgumentRam")
            Case 1
                Return True
            Case Else
                Return False
        End Select
    End Function

    Public Sub New(Instance As McInstance, UseInstanceSettings As Boolean, AvailableBytes As ULong)
        AvailableMiB = CLng(AvailableBytes \ 1048576UL)
        Dim RamType = If(UseInstanceSettings AndAlso Instance IsNot Nothing,
                         Settings.Get(Of Integer)("VersionRamType", Instance:=Instance), 2)
        Dim GlobalSettings = RamType = 2
        If GlobalSettings Then RamType = Settings.Get(Of Integer)("LaunchRamType")
        Mode = If(GlobalSettings, "全局", "实例") & If(RamType = 0, "自动", "自定义")
        If RamType = 0 Then
            If Instance IsNot Nothing AndAlso Not Instance.IsLoaded Then Instance.Load()
            If Instance IsNot Nothing AndAlso Instance.Modable Then
                Dim Folder = Instance.PathIndie & "mods\"
                Dim Incomplete = False
                Dim Count = CountEnabled(Folder, Incomplete)
                '旧 Forge 还会加载对应原版版本目录。不要把 1.12 的目录名补成 1.12.0。
                Dim Version = Instance.Version
                If Version.ModLoaders.HasFlagF(ModLoaders.Forge) AndAlso Version.Vanilla.Major < 13 AndAlso
                   Version.VanillaName.RegexCheck("^1\.[0-9]+(?:\.[0-9]+)?\z") Then
                    Count += CountEnabled(Folder & Version.VanillaName & "\", Incomplete)
                End If
                ModCount = Count
                ModCountIncomplete = Incomplete
            End If
            Dim Available = Math.Round(AvailableBytes / 1073741824.0 * 10) / 10
            SizeGiB = AutomaticSize(Available, ModCount, Instance IsNot Nothing AndAlso Instance.Version.HasOptiFine)
        Else
            Dim Value = If(GlobalSettings, Settings.Get(Of Integer)("LaunchRamCustom"),
                           Settings.Get(Of Integer)("VersionRamCustom", Instance:=Instance))
            Select Case Value
                Case Is <= 12
                    SizeGiB = Value * 0.1 + 0.3
                Case Is <= 25
                    SizeGiB = (Value - 12) * 0.5 + 1.5
                Case Is <= 33
                    SizeGiB = (Value - 25) + 8
                Case Else
                    SizeGiB = (Value - 33) * 2 + 16
            End Select
        End If
        SizeMiB = CInt(Math.Floor(SizeGiB * 1024))
    End Sub

    Private Shared Function CountEnabled(Folder As String, ByRef Incomplete As Boolean) As Integer
        Try
            Dim Dir = DirectoryUtils.GetInfo(Folder)
            'DirectoryInfo.Exists 也会把拒绝访问报告为 False。只有确实不存在的目录才按空目录处理。
            Try
                IO.File.GetAttributes(Dir.FullName)
            Catch ex As Exception When TypeOf ex Is IO.DirectoryNotFoundException OrElse TypeOf ex Is IO.FileNotFoundException
                Return 0
            End Try
            Dim Count = 0
            For Each File In Dir.EnumerateFiles()
                Select Case File.Extension.Lower
                    Case ".jar", ".zip", ".litemod"
                        Count += 1
                End Select
            Next
            Return Count
        Catch ex As Exception When TypeOf ex Is IO.IOException OrElse TypeOf ex Is UnauthorizedAccessException OrElse TypeOf ex Is Security.SecurityException
            '目录在扫描期间被移动或不可读时，保留其他目录的结果。仅在启动时报告，避免设置页每秒重复记日志。
            Incomplete = True
            Return 0
        End Try
    End Function

    Private Shared Function AutomaticSize(Available As Double, Count As Integer?, OptiFine As Boolean) As Double
        Dim Minimum = 0.5, Target1 = 1.5, Target2 = 2.5, Target3 = 4.0
        If Count.HasValue Then
            Minimum += Count.Value / 150
            Target1 += Count.Value / 90
            Target2 = 2.7 + Count.Value / 50
            Target3 = 4.5 + Count.Value / 25
        ElseIf OptiFine Then
            Target2 = 3
            Target3 = 5
        End If
        '保留原有四档分配，达到各档目标后降低从剩余可用内存中分给堆的比例。
        Dim Size = Math.Min(Available, Target1)
        Available -= Target1
        If Available >= 0.1 Then
            Size += Math.Min(Available * 0.7, Target2 - Target1)
            Available -= (Target2 - Target1) / 0.7
        End If
        If Available >= 0.1 Then
            Size += Math.Min(Available * 0.4, Target3 - Target2)
            Available -= (Target3 - Target2) / 0.4
        End If
        If Available >= 0.1 Then Size += Math.Min(Available * 0.15, Target3)
        Return Math.Round(Math.Max(Size, Minimum), 1)
    End Function

    ''' <summary>用内存设置生成唯一的堆上限。保留初始堆、GC 和系统属性等其他参数。</summary>
    Public Function ApplyTo(Args As List(Of String)) As Integer
        Dim Removed = Args.RemoveAll(Function(Arg) Arg.Trim(""""c).RegexCheck("^(?:-Xmx|-XX:MaxHeapSize=)\d+[kKmMgGtT]?$"))
        Args.Add($"-Xmx{SizeMiB}m")
        Return Removed
    End Function
End Class
