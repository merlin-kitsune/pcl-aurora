'按实例、物理目录及游戏环境隔离。只缓存双平台均已完成的查询，包含没有匹配项目的 ZIP。
Friend Class LocalPackCache
    Private ReadOnly Scope As String
    Private ReadOnly FileName As String
    Private ReadOnly Kind As ResourceTypes

    Public Sub New(Context As String, Folder As String, Category As ResourceTypes)
        Scope = Context & "|" & Folder & "|" & Category.ToString()
        FileName = Path.Combine(PathTemp, "Cache", $"LocalPack-{Scope.GetStableHashCode()}.json")
        Kind = Category
    End Sub

    Public Shared Function Fresh(Checked As Date) As Boolean
        Dim Age = Date.UtcNow - Checked
        Return Age >= TimeSpan.Zero AndAlso Age < TimeSpan.FromHours(6)
    End Function

    Friend Shared Function ContextFor(Instance As McInstance) As String
        Return $"{Instance.PathVersion}|{Instance.PathIndie}|{Instance.Version.VanillaName}|{CInt(Instance.Version.ModLoaders)}|{Instance.Version.HasOptiFine}"
    End Function

    '整合包页只按文件哈希读取名称和图标，不复用过期的更新判断。
    Friend Function ReadRecords() As JObject
        Dim Text = FileUtils.TryReadAsString(FileName)
        If String.IsNullOrWhiteSpace(Text) Then Return Nothing
        Dim Data = JObject.Parse(Text)
        Return If(CStr(Data("scope")) = Scope, Data, Nothing)
    End Function

    Public Sub Restore(Files As List(Of LocalPack))
        If Not Files.Any(Function(p) p.Fingerprint IsNot Nothing AndAlso p.CheckedUtc = Date.MinValue) Then Return
        Try
            Dim Data = ReadRecords()
            If Data Is Nothing Then Return
            For i = 0 To Files.Count - 1
                Dim Local = Files(i)
                If Local.Fingerprint Is Nothing OrElse Local.CheckedUtc <> Date.MinValue Then Continue For
                Dim Record = TryCast(Data(Local.Fingerprint.Sha1), JObject)
                If Record Is Nothing Then Continue For
                Dim Checked = Record("checkedUtc").ToObject(Of Date)().ToUniversalTime()
                If Not Fresh(Checked) Then Continue For
                Dim Pack = Local.LocalCopy()
                Pack.FromJson(Record, RegisterInCache:=False)
                If Record.ContainsKey("other") Then Pack.OtherProject = New ResourceProject(Record("other"), RegisterInCache:=False)
                If Pack.Project IsNot Nothing AndAlso Pack.Project.Types <> Kind Then Continue For
                If Pack.ProjectVersion IsNot Nothing AndAlso (Pack.ProjectVersion.Hash <> Local.Fingerprint.Sha1 OrElse Pack.ProjectVersion.ResourceType <> Kind) Then Continue For
                If Pack.HasUpdate AndAlso (Pack.ProjectVersion Is Nothing OrElse Pack.UpdateFile.ResourceType <> Kind OrElse
                    Not Pack.UpdateFile.DownloadAvailable OrElse Not Pack.ChangelogUrls.Any()) Then Continue For
                Pack.Source = CStr(Record("source"))
                Pack.Problem = CStr(Record("problem"))
                Pack.CheckedUtc = Checked
                Files(i) = Pack
            Next
        Catch ex As Exception
            Logger.Warn(ex, $"读取{Kind}更新缓存失败", LogBehavior.None)
        End Try
    End Sub

    Public Sub Save(Files As List(Of LocalPack), Token As CancellationToken)
        Try
            Dim Data As New JObject From {{"scope", Scope}}
            For Each Pack In Files
                If Pack.Fingerprint Is Nothing OrElse Not Fresh(Pack.CheckedUtc) Then Continue For
                Dim Record = Pack.ToJson()
                If Pack.OtherProject IsNot Nothing Then Record("other") = Pack.OtherProject.ToJson()
                Record("checkedUtc") = Pack.CheckedUtc
                If Pack.Source IsNot Nothing Then Record("source") = Pack.Source
                If Pack.Problem IsNot Nothing Then Record("problem") = Pack.Problem
                Data(Pack.Fingerprint.Sha1) = Record
            Next
            If Not Token.IsCancellationRequested Then FileUtils.Write(FileName, Data.ToString(Formatting.None))
        Catch ex As Exception
            Logger.Warn(ex, $"写入{Kind}更新缓存失败", LogBehavior.None)
        End Try
    End Sub
End Class
