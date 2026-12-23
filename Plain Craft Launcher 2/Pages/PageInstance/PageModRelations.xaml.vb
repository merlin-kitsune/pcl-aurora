Public Class PageModRelations
    Implements IRefreshable

    Private Pending As CancellationTokenSource
    Private Report As ModRelationReport
    Private Instance As McInstance
    Private VisibleRows As New List(Of ModRelationRow)

    Private Sub Unload() Handles Me.Unloaded
        Pending?.Cancel()
    End Sub

    Public Async Sub Refresh() Implements IRefreshable.Refresh
        If Not IsLoaded OrElse PageInstanceLeft.Instance Is Nothing Then Return
        Pending?.Cancel()
        Dim Target = PageInstanceLeft.Instance
        Dim Folder = Target.PathIndie & "mods\"
        Dim Version = Target.Version
        Dim SelectFirst = Report Is Nothing OrElse Target IsNot Instance
        Instance = Target
        Report = Nothing
        Using Source As New CancellationTokenSource()
            Pending = Source
            Dim Token = Source.Token
            BtnRefresh.IsEnabled = False
            PanList.SetRows(0, 48, Nothing)
            LabSummary.Text = "正在读取 Mod 依赖和内嵌文件…"
            Try
                Dim Result = Await Task.Run(
                Function()
                    Using UiDiagnostics.Track("读取 Mod 关系")
                        Dim Files = DiscoverLocalMods(Folder, Target, Function() Token.IsCancellationRequested)
                        Token.ThrowIfCancellationRequested()
                        Return New ModRelationReport(Files.Select(Function(m) m.File.FullName), Version.VanillaName, Version.ModLoaders, Token)
                    End Using
                End Function, Token)
                If Token.IsCancellationRequested OrElse Target IsNot PageInstanceLeft.Instance Then Return
                Report = Result
                If SelectFirst AndAlso Report.Rows.Count > 0 Then
                    Dim First = Report.Rows.Min(Function(r) CInt(r.Group))
                    Dim Tabs = {TabWarning, TabConflict, TabDependency, TabBundled, TabImpact}
                    Tabs(First).Checked = True
                End If
                Render()
            Catch ex As Exception When Token.IsCancellationRequested
                Return
            Catch ex As Exception
                Logger.Warn(ex, "读取 Mod 关系失败")
                LabSummary.Text = "检查失败。" & ex.GetDisplay(False)
            Finally
                If Pending Is Source Then
                    Pending = Nothing
                    BtnRefresh.IsEnabled = True
                End If
            End Try
        End Using
    End Sub

    Private Sub LoadReport() Handles Me.Loaded, BtnRefresh.Click
        Refresh()
    End Sub

    Private Sub Render() Handles SearchBox.TextChanged, TabWarning.Check, TabConflict.Check, TabDependency.Check, TabBundled.Check, TabImpact.Check
        If Report Is Nothing Then Return
        Dim Search = SearchBox.Text.Trim()
        Dim Groups = Report.Rows.Where(Function(r) Search = "" OrElse r.SearchText.ContainsIgnoreCase(Search)).
            ToLookup(Function(r) r.Group)
        TabWarning.Text = $"警告 ({Groups(ModRelationGroup.Warning).Count()})"
        TabConflict.Text = $"冲突 ({Groups(ModRelationGroup.Conflict).Count()})"
        TabDependency.Text = $"依赖 ({Groups(ModRelationGroup.Dependency).Count()})"
        TabBundled.Text = $"内嵌 Mod ({Groups(ModRelationGroup.Bundled).Count()})"
        TabImpact.Text = $"停用影响 ({Groups(ModRelationGroup.Impact).Count()})"
        Dim Group = ModRelationGroup.Warning
        If TabConflict.Checked Then Group = ModRelationGroup.Conflict
        If TabDependency.Checked Then Group = ModRelationGroup.Dependency
        If TabBundled.Checked Then Group = ModRelationGroup.Bundled
        If TabImpact.Checked Then Group = ModRelationGroup.Impact
        VisibleRows = Groups(Group).ToList()
        LabSummary.Text = $"{Instance.Name} · 已分析 {Report.FileCount} 个文件"
        If Report.SkippedCount > 0 Then LabSummary.Text &= $"，{Report.SkippedCount} 项未能完整解析"
        If VisibleRows.Count = 0 Then
            LabSummary.Text &= If(Search <> "", " · 此分类下没有匹配结果", " · 此分类下没有记录")
        ElseIf Group = ModRelationGroup.Impact Then
            LabSummary.Text &= " · 点击预览停用后受影响的 Mod，不会修改文件"
        Else
            LabSummary.Text &= " · 点击条目可查看详情"
        End If
        PanBack.ScrollToHome()
        PanList.SetRows(VisibleRows.Count, 48, AddressOf CreateRow)
    End Sub

    Private CheckingImpact As Boolean
    Private Async Sub ShowImpact(Relation As ModRelationRow)
        If CheckingImpact OrElse Report Is Nothing Then Return
        CheckingImpact = True
        Dim Snapshot = Report
        Try
            Dim Affected = Await Task.Run(Function() Snapshot.FindAffectedFiles({Relation.FilePath}))
            If Not IsLoaded OrElse Snapshot IsNot Report OrElse Instance IsNot PageInstanceLeft.Instance OrElse Not TabImpact.Checked Then Return
            Dim Message = "根据已解析的依赖，停用此文件不会使其他 Mod 失去必需的前置。"
            If Affected.Length > 0 Then
                Message = $"停用 {Relation.Detail} 后，以下 {Affected.Length} 个 Mod 将直接或间接失去必需的前置。" & vbCrLf &
                    String.Join(vbCrLf, Affected.Take(30).Select(Function(f) IO.Path.GetFileName(f)))
                If Affected.Length > 30 Then Message &= vbCrLf & $"另有 {Affected.Length - 30} 个文件。"
            End If
            If Snapshot.SkippedCount > 0 Then Message &= vbCrLf & "部分文件未能完整解析，结果可能不完整。"
            MyMsgBox(Message, "停用影响预览 · " & Relation.Title)
        Catch ex As Exception
            Logger.Warn(ex, "检查 Mod 停用影响失败")
            If IsLoaded AndAlso Snapshot Is Report Then Hint("检查停用影响失败，请重新检查 Mod 关系。", HintType.Red)
        Finally
            CheckingImpact = False
        End Try
    End Sub

    Private Function CreateRow(Index As Integer, Previous As FrameworkElement) As FrameworkElement
        Dim Relation = VisibleRows(Index)
        Dim Row As New MyListItem With {.Height = 48, .Title = Relation.Title, .Info = Relation.Detail,
            .ToolTip = Relation.Title & vbCrLf & Relation.Detail, .IsScaleAnimationEnabled = False, .Type = MyListItem.CheckType.Clickable}
        AddHandler Row.Click,
            Sub()
                If Relation.Group = ModRelationGroup.Impact Then
                    ShowImpact(Relation)
                ElseIf Relation.FilePath = "" Then
                    MyMsgBox(Relation.Detail, Relation.Title)
                ElseIf MyMsgBox(Relation.Detail & vbCrLf & Relation.FilePath, Relation.Title, "打开文件位置", "返回") = 1 Then
                    OpenExplorer(Relation.FilePath)
                End If
            End Sub
        Return Row
    End Function
End Class
