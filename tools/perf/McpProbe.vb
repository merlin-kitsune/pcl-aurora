Imports PCL.Mcp
Imports System.Net.Http
Imports System.Text
Imports System.Windows.Interop

'仅加入测试副本。窗口不显示，剪贴板、弹窗答复和网络平台由 prepare.py 替换。
Friend Module McpProbe
    Private ReadOnly Home As String = Environment.GetEnvironmentVariable("PCL_PERF") & "\"
    Private ReadOnly Client As New HttpClient(New HttpClientHandler With {.UseProxy = False}) With {.Timeout = TimeSpan.FromSeconds(10)}
    Private Key As String
    Private Allow As Boolean
    Private Questions As Integer
    Friend LastCopied As String
    Friend LocalPack As String
    Friend Sub Copy(Data As System.Windows.DataObject, ProtectedValue As Boolean)
        Verify(Data.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing") = ProtectedValue, "clipboard privacy")
        Verify(Data.GetDataPresent("CanIncludeInClipboardHistory") = ProtectedValue, "clipboard history flag")
        Verify(Data.GetDataPresent("CanUploadToCloudClipboard") = ProtectedValue, "clipboard cloud flag")
        If ProtectedValue Then
            For Each Pair In {("ExcludeClipboardContentFromMonitorProcessing", 1),
                              ("CanIncludeInClipboardHistory", 0),
                              ("CanUploadToCloudClipboard", 0)}
                Dim Raw = TryCast(Data.GetData(Pair.Item1), MemoryStream)
                Verify(Raw IsNot Nothing AndAlso Raw.Length = 4, "clipboard dword size " & Pair.Item1)
                Verify(BitConverter.ToInt32(Raw.ToArray(), 0) = Pair.Item2, "clipboard dword value " & Pair.Item1)
            Next
        End If
        LastCopied = Data.GetText()
    End Sub
    Friend RealDialog As Boolean
    Private Session As String
    Private InstallJob As McInstallRequest
    Private ReadOnly InstallGate As New ManualResetEventSlim()
    Friend SaveTarget As String = Home & "download\demo.zip"

    Private Sub Verify(Condition As Boolean, Title As String)
        If Not Condition Then Throw New Exception("MCP " & Title)
    End Sub
    Private Sub Mark(Text As String)
        File.AppendAllText(Home & "measure.tsv", Text & " OK" & vbLf)
    End Sub
    Private LastQuestion As String
    Private ExportFilter As String
    Friend Function ExportPath(Extension As String, Display As String) As String
        ExportFilter = Extension
        Verify(LastQuestion.Contains(Display) AndAlso LastQuestion.Contains($"（.{Extension}）"), "confirmed export format")
        Return SaveTarget
    End Function
    Friend Function Decide(Question As String) As Integer
        LastQuestion = Question
        Questions += 1
        Return If(Allow, 1, 2)
    End Function
    Friend Function Install(Job As McInstallRequest) As List(Of LoaderBase)
        If Job.Components.ModLoaderVersions.Any Then
            Verify(Job.Components.ModLoaderVersions(ModLoaders.Fabric) = "0.16.10", "exact Fabric selection")
            Return McInstallLoadersGet(Job)
        End If
        Verify(Job.InstanceFolder = Home & "game\versions\1.21.1\" AndAlso Job.Components.MinecraftVersion = "1.21.1", "installation target")
        InstallJob = Job
        Return New List(Of LoaderBase) From {New LoaderTask(Of String, Integer)("mock install",
            Sub()
                If Not InstallGate.Wait(6000) Then Throw New TimeoutException()
            End Sub)}
    End Function
    Friend Function Download(Version As ResourceVersion, Target As String, Reason As ResourceVersion.DownloadReason) As NetFile
        Verify((Path.GetDirectoryName(Target) = Path.GetDirectoryName(SaveTarget) OrElse
            PathUtils.IsParentOf(Home & "game/versions/packs", Target)) AndAlso Target.EndsWith(".pcltmp"), "save target")
        Dim Local = New ResourceVersion With {.DownloadUrls = New List(Of String) From {Environment.GetEnvironmentVariable("BENCH_URL") & "/" & Version.FileName},
            .Hash = Version.Hash, .Size = Version.Size, .FileName = Version.FileName}
        Return Local.ToNetFile(Target, Reason)
    End Function

    Private Async Function Send(Method As String, Optional Parameters As JObject = Nothing, Optional Expected As Integer = 200,
                                Optional Origin As String = Nothing, Optional Modern As Boolean = False,
                                Optional Mismatch As Boolean = False, Optional Cancel As CancellationToken = Nothing) As Task(Of JObject)
        Dim Request As New HttpRequestMessage(If(Method = "GET", HttpMethod.Get, HttpMethod.Post), McpServer.Address)
        If Key IsNot Nothing Then Request.Headers.Add("Authorization", "Bearer " & Key)
        If Not Modern AndAlso Session IsNot Nothing Then Request.Headers.Add("Mcp-Session-Id", Session)
        If Origin IsNot Nothing Then Request.Headers.Add("Origin", Origin)
        If Method <> "GET" Then
            If Parameters Is Nothing Then Parameters = New JObject
            If Modern Then
                Request.Headers.Add("MCP-Protocol-Version", "2026-07-28")
                Request.Headers.Add("Mcp-Method", If(Mismatch, "wrong", Method))
                If Method = "tools/call" Then Request.Headers.Add("Mcp-Name", CStr(Parameters("name")))
                Parameters("_meta") = New JObject From {
                    {"io.modelcontextprotocol/protocolVersion", "2026-07-28"},
                    {"io.modelcontextprotocol/clientCapabilities", New JObject}}
            End If
            Dim Body = JObject.FromObject(New With {.jsonrpc = "2.0", .method = Method, .params = Parameters})
            If Not Method.StartsWith("notifications/") Then Body("id") = 123
            Request.Content = New StringContent(Body.ToString(), Encoding.UTF8, "application/json")
        End If
        Using Response = Await Client.SendAsync(Request, Cancel)
            If Method = "initialize" Then Session = Response.Headers.GetValues("Mcp-Session-Id").Single()
            Verify(CInt(Response.StatusCode) = Expected, Method & " " & CInt(Response.StatusCode))
            If Expected <> 200 AndAlso Expected <> 400 Then Return Nothing
            Dim Json = Await Response.Content.ReadAsStringAsync()
            Verify(Not Json.Contains(Home) AndAlso Not Json.Contains(Key), "response privacy")
            Return JObject.Parse(Json)
        End Using
    End Function

    Private Async Function InvokeTool(Name As String, Optional Args As Object = Nothing, Optional Fails As Boolean = False) As Task(Of JObject)
        Dim Params = New JObject From {{"name", Name}, {"arguments", If(Args Is Nothing, New JObject, JObject.FromObject(Args))}}
        Dim Response = Await Send("tools/call", Params)
        Dim Result = Response("result")
        Verify(Result IsNot Nothing AndAlso CBool(Result("isError")) = Fails, Name & " " & Response.ToString().Substring(0, Math.Min(350, Response.ToString().Length)))
        Verify(JToken.DeepEquals(Result("structuredContent"), JObject.Parse(CStr(Result("content")(0)("text")))), "structured content")
        Return DirectCast(Result("structuredContent"), JObject)
    End Function

    '取消 HttpClient 的读取未必立即断开连接。显式关闭回环连接，确保测试覆盖服务端断线处理。
    Private Async Function OpenConfirmation(Data As JObject) As Task(Of Net.Sockets.TcpClient)
        Dim Url As New Uri(McpServer.Address)
        Dim Socket As New Net.Sockets.TcpClient()
        Await Socket.ConnectAsync(Url.Host, Url.Port)
        Data("_meta") = New JObject From {{"io.modelcontextprotocol/protocolVersion", "2026-07-28"},
            {"io.modelcontextprotocol/clientCapabilities", New JObject}}
        Dim Body = Encoding.UTF8.GetBytes(JObject.FromObject(New With {.jsonrpc = "2.0", .method = "tools/call", .params = Data, .id = 123}).ToString())
        Dim Headers = Encoding.ASCII.GetBytes(String.Join(vbCrLf, {
            "POST " & Url.PathAndQuery & " HTTP/1.1", "Host: " & Url.Authority, "Authorization: Bearer " & Key,
            "Content-Type: application/json", "Content-Length: " & Body.Length, "MCP-Protocol-Version: 2026-07-28",
            "Mcp-Method: tools/call", "Mcp-Name: pcl_select_instance", "", ""}))
        Await Socket.GetStream().WriteAsync(Headers, 0, Headers.Length)
        Await Socket.GetStream().WriteAsync(Body, 0, Body.Length)
        Return Socket
    End Function

    Private Async Function CheckCancellation(Target As Object) As Task
        RealDialog = True
        For Each Mode In {0, 1, 2}
            Dim Modern = Mode > 0
            Dim Data = JObject.FromObject(New With {.name = "pcl_select_instance", .arguments = Target})
            Using Socket = If(Modern, Await OpenConfirmation(Data), Nothing)
                Dim Waiting = If(Modern, Nothing, Send("tools/call", Data))
                For i = 1 To 100
                    If FrmMain.PanMsg.Children.Count > 0 Then Exit For
                    Await Task.Delay(20)
                Next
                Verify(FrmMain.PanMsg.Children.Count = 1, "real prompt")
                Await Task.Delay(180)
                If Modern Then
                    Socket.LingerState = New Net.Sockets.LingerOption(True, 0)
                    Socket.Close()
                    If Mode = 2 Then
                        Await Task.Delay(25)
                        DirectCast(FrmMain.PanMsg.Children(0), MyMsgText).Btn1_Click()
                    End If
                Else
                    Dim Original = Session
                    Session = Guid.NewGuid().ToString("N")
                    Await Send("notifications/cancelled", New JObject From {{"requestId", 123}}, Expected:=202)
                    Await Task.Delay(320)
                    Verify(FrmMain.PanMsg.Children.Count = 1 AndAlso Not Waiting.IsCompleted, "cross-session cancel")
                    Session = Original
                    Await Send("notifications/cancelled", New JObject From {{"requestId", 123}}, Expected:=202)
                    Verify(CBool((Await Waiting)("result")("isError")), "legacy cancellation")
                End If
                For i = 1 To 120
                    If FrmMain.PanMsg.Children.Count = 0 Then Exit For
                    Await Task.Delay(25)
                Next
                Verify(FrmMain.PanMsg.Children.Count = 0 AndAlso McInstanceSelected Is Nothing, "dismiss cancelled confirmation " & Mode & ", count=" & FrmMain.PanMsg.Children.Count & ", selected=" & (McInstanceSelected IsNot Nothing))
            End Using
        Next
        RealDialog = False
        Mark("MCP legacy cancellation, concurrent session isolation, HTTP disconnect and WPF dialog dismissal")
    End Function

    Private Async Function Exercise(Instance As McInstance, SettingsPage As PageSetupSystem) As Task
        Await Send("ping", Expected:=401)
        Key = "invalid"
        Await Send("ping", Expected:=401)
        SettingsPage.McpCopy(SettingsPage.BtnMcpJson, EventArgs.Empty)
        Dim Config = JObject.Parse(LastCopied)("mcpServers")("pcl-aurora")
        Verify(CStr(Config("url")) = McpServer.Address AndAlso CStr(Config("headers")("Authorization")) = "Bearer " & ModMcp.Server.Key, "JSON")
        SettingsPage.McpCopy(SettingsPage.BtnMcpKey, EventArgs.Empty)
        Key = LastCopied
        SettingsPage.McpCopy(SettingsPage.BtnMcpPrompt, EventArgs.Empty)
        Verify(LastCopied.Contains("pcl-aurora") AndAlso LastCopied.Contains(McpServer.Address) AndAlso Not LastCopied.Contains(Key), "prompt")
        SettingsPage.McpCopy(SettingsPage.BtnMcpAddress, EventArgs.Empty)
        Verify(LastCopied = McpServer.Address, "address")
        Await Send("ping", Expected:=403, Origin:="https://example.invalid")
        Await Send("GET", Expected:=405)
        '无尾斜杠 /mcp 与 DELETE 会话终止以及较新协议版本协商回落
        Dim UrlNoSlash = McpServer.Address.TrimEnd("/"c)
        Using ReqNoSlash As New HttpRequestMessage(HttpMethod.Post, UrlNoSlash)
            ReqNoSlash.Headers.Add("Authorization", "Bearer " & Key)
            ReqNoSlash.Content = New StringContent("{""jsonrpc"":""2.0"",""method"":""ping"",""id"":124}", Encoding.UTF8, "application/json")
            Using Resp = Await Client.SendAsync(ReqNoSlash)
                Verify(CInt(Resp.StatusCode) = 200, "no trailing slash " & CInt(Resp.StatusCode))
            End Using
        End Using
        Using ReqDelete As New HttpRequestMessage(HttpMethod.Delete, McpServer.Address)
            ReqDelete.Headers.Add("Authorization", "Bearer " & Key)
            Using Resp = Await Client.SendAsync(ReqDelete)
                Verify(CInt(Resp.StatusCode) = 204, "DELETE " & CInt(Resp.StatusCode))
            End Using
        End Using
        Using ReqNegotiate As New HttpRequestMessage(HttpMethod.Post, McpServer.Address)
            ReqNegotiate.Headers.Add("Authorization", "Bearer " & Key)
            ReqNegotiate.Headers.Add("MCP-Protocol-Version", "2099-01-01")
            ReqNegotiate.Content = New StringContent("{""jsonrpc"":""2.0"",""method"":""initialize"",""id"":125,""params"":{""protocolVersion"":""2099-01-01"",""capabilities"":{},""clientInfo"":{""name"":""pcl-test"",""version"":""1""}}}", Encoding.UTF8, "application/json")
            Using Resp = Await Client.SendAsync(ReqNegotiate)
                Verify(CInt(Resp.StatusCode) = 200, "negotiate status " & CInt(Resp.StatusCode))
                Dim Body = JObject.Parse(Await Resp.Content.ReadAsStringAsync())
                Verify(CStr(Body("result")("protocolVersion")) = "2025-11-25", "negotiate version")
            End Using
        End Using
        Dim LocalEndpoint As New Uri(McpServer.Address)
        Using ReqHost As New HttpRequestMessage(HttpMethod.Post, McpServer.Address)
            ReqHost.Headers.Add("Authorization", "Bearer " & Key)
            ReqHost.Headers.Host = "localhost:" & LocalEndpoint.Port
            ReqHost.Headers.Add("Origin", "http://localhost:" & LocalEndpoint.Port)
            ReqHost.Content = New StringContent("{""jsonrpc"":""2.0"",""method"":""ping"",""id"":126}", Encoding.UTF8, "application/json")
            Using Resp = Await Client.SendAsync(ReqHost)
                Verify(CInt(Resp.StatusCode) = 200, "localhost host/origin " & CInt(Resp.StatusCode))
            End Using
        End Using
        Dim Hello = Await Send("initialize", JObject.FromObject(New With {.protocolVersion = "2025-11-25", .capabilities = New JObject,
            .clientInfo = New With {.name = "pcl-test", .version = "1"}}))
        Verify(CStr(Hello("result")("protocolVersion")) = "2025-11-25", "initialize")
        Await Send("notifications/initialized", Expected:=202)
        Dim Discovery = Await Send("server/discover", Modern:=True)
        Verify(CStr(Discovery("result")("supportedVersions")(0)) = "2026-07-28", "discover")
        Dim BadHeader = Await Send("tools/list", Expected:=400, Modern:=True, Mismatch:=True)
        Verify(CInt(BadHeader("error")("code")) = -32020, "metadata validation")
        Dim Listed = Await Send("tools/list", Modern:=True)
        Verify(Listed("result")("tools").Count = 34 AndAlso CStr(Listed("result")("cacheScope")) = "private" AndAlso
            Discovery("result")("ttlMs") IsNot Nothing, "list")
        Dim exportSchema = Listed("result")("tools").Single(Function(tool) CStr(tool("name")) = "pcl_export_modpack")("inputSchema")
        Verify(CStr(exportSchema("properties")("preset")("default")) = "configured" AndAlso
               Not exportSchema("required").Any(Function(field) CStr(field) = "preset"), "default pack preset")
        Dim formats = exportSchema("properties")("format")
        Verify(JToken.DeepEquals(formats("enum"), New JArray("mrpack", "zip")) AndAlso CStr(formats("default")) = "mrpack" AndAlso
               Not exportSchema("required").Any(Function(field) CStr(field) = "format"), "export schema")
        Dim BadArgs = Await Send("tools/call", JObject.FromObject(New With {.name = "pcl_status", .arguments = New With {.path = "../"}}))
        Verify(CInt(BadArgs("error")("code")) = -32602, "unknown field")
        Dim Hello2 = Await Send("tools/call", New JObject From {{"name", "pcl_status"}}, Modern:=True)
        Verify(Not CBool(Hello2("result")("structuredContent")("actionsEnabled")), "read only")
        Dim Python = Environment.GetEnvironmentVariable("PCL_PERF_MCP_SDK")
        If Not String.IsNullOrEmpty(Python) Then
            Dim Start As New ProcessStartInfo(Python, "-I ../../tools/perf/mcp_client.py") With {
                .UseShellExecute = False, .CreateNoWindow = True, .RedirectStandardInput = True, .RedirectStandardOutput = True}
            Using Sdk = Process.Start(Start)
                Sdk.StandardInput.Write(ModMcp.Server.ConfigJson)
                Sdk.StandardInput.Close()
                Verify(Await Task.Run(Function() Sdk.WaitForExit(15000)) AndAlso Sdk.ExitCode = 0, "SDK")
                Mark(Sdk.StandardOutput.ReadToEnd().Trim())
            End Using
        End If
        Mark("MCP local auth, JSON, prompt, legacy and modern discovery, headers and schemas")
        Dim List = Await InvokeTool("pcl_list_instances")
        Verify(List("items").Count = 1, "hidden instances")
        Dim Id = CStr(List("items")(0)("instanceId"))
        Dim Target = New With {.instanceId = Id}
        Dim Details = Await InvokeTool("pcl_get_instance", Target)
        Verify(CStr(Details("minecraft")) = "1.21.1", "game metadata")
        Dim Inventory = Await InvokeTool("pcl_list_resources", New With {.instanceId = Id, .limit = 2})
        Verify(CInt(Inventory("nextOffset")) = 2 AndAlso CBool(Inventory("items")(0)("disabled")), "local content")
        Inventory = Await InvokeTool("pcl_list_resources", Target)
        Verify(Inventory("items").Count = 4 AndAlso Not Inventory.ToString().Contains("private"), "no saves")
        Dim Pack = Await InvokeTool("pcl_get_modpack", Target)
        Verify(CStr(Pack("name")) = "demo", "modpack")
        Dim Audit = Await InvokeTool("pcl_verify_modpack", Target)
        Verify(CInt(Audit("counts")("缺失")) = 1, "verify modpack")
        Dim NextRelease = Await InvokeTool("pcl_check_modpack_updates", Target)
        Verify(CStr(NextRelease("recommendedId")) = "next", "updates")
        Dim Games = Await InvokeTool("pcl_list_game_versions")
        Verify(CStr(Games("items")(0)("id")) = "1.21.1", "list game")
        Await InvokeTool("pcl_list_tasks")
        Mark("MCP instances, privacy, pagination, inventory, modpack integrity and update")
        Dim Projects = Await InvokeTool("pcl_search_resources", New With {.platform = "Modrinth", .kind = "resourcepack", .query = "Demo"})
        Verify(CStr(Projects("items")(0)("projectId")) = "demo", "resource search")
        Dim Releases = Await InvokeTool("pcl_list_resource_versions", New With {.platform = "Modrinth", .projectId = "demo", .gameVersion = "1.21.1-rc1"})
        Verify(CStr(Releases("items")(0)("versionId")) = "demo1", "resource versions")
        Dim CF = Await InvokeTool("pcl_search_resources", New With {.platform = "CurseForge", .kind = "resourcepack", .query = "Demo"})
        Verify(CStr(CF("items")(0)("projectId")) = "61", "CF project")
        Dim CFVersions = Await InvokeTool("pcl_list_resource_versions", New With {.platform = "CurseForge", .projectId = "61", .gameVersion = "1.21.1"})
        Verify(CStr(CFVersions("items")(0)("versionId")) = "11122", "CF version")
        Mark("MCP CurseForge and Modrinth catalog, exact prerelease filter")
        Await InvokeTool("pcl_select_instance", Target, True)
        Verify(Questions = 0, "no read-only prompt")
        SettingsPage.CheckMcpActions.SetChecked(True, True)
        Await InvokeTool("pcl_select_instance", Target, True)
        Verify(Questions = 1 AndAlso McInstanceSelected Is Nothing, "decline")
        Await CheckCancellation(Target)
        Allow = True
        Await InvokeTool("pcl_select_instance", Target)
        Verify(McInstanceSelected Is Instance, "select")
        Await InvokeTool("pcl_install_game", New With {.gameVersion = "packs"}, True)
        Dim InstallResult = Await InvokeTool("pcl_install_game", New With {.gameVersion = "1.21.1"})
        Verify(CInt(InstallResult("taskId")) > 0 AndAlso Not McInstallStart(InstallJob), "prevent parallel install")
        Try
            Dim ImportJob As New LoaderCombo(Of String)("pack", New List(Of LoaderBase))
            StartInstanceInstall(ImportJob, InstallJob.InstanceFolder)
            Throw New Exception("pack import used active instance")
        Catch ex As OperationCanceledException
        End Try
        Dim FileArgs = New With {.platform = "Modrinth", .projectId = "demo", .versionId = "demo1"}
        Dim OriginalDestination = SaveTarget
        Directory.CreateDirectory(InstallJob.InstanceFolder)
        SaveTarget = Path.Combine(InstallJob.InstanceFolder, "demo.zip")
        Await InvokeTool("pcl_request_download", FileArgs, True)
        Verify(Not File.Exists(SaveTarget), "download during installation")
        InstallGate.Set()
        Await Task.Delay(300)
        Await InvokeTool("pcl_request_download", FileArgs)
        Verify(ModpackManager.ReserveInstallation(InstallJob.InstanceFolder) Is Nothing, "install during download")
        For i = 1 To 250
            If File.Exists(SaveTarget) AndAlso ModpackManager.ResourceDownloads.IsEmpty Then Exit For
            Await Task.Delay(20)
        Next
        Dim Release = ModpackManager.ReserveInstallation(InstallJob.InstanceFolder)
        Verify(File.Exists(SaveTarget) AndAlso Release IsNot Nothing, "release after download")
        Dim PriorInstall = Await InvokeTool("pcl_get_task", New With {.taskId = CInt(InstallResult("taskId"))})
        Verify(CStr(PriorInstall("state")) = "finished", "later reservations do not reopen terminal tasks")
        Release()
        Mark("MCP mutual exclusion between active installation and resource download")
        Dim Lease = ModpackManager.ReserveInstallation(Home & "game\versions\link")
        Verify(Lease IsNot Nothing, "directory alias reserve")
        SaveTarget = Home & "downloads-elsewhere\demo.zip"
        Await InvokeTool("pcl_request_download", FileArgs, True)
        Verify(Not File.Exists(SaveTarget), "directory alias collision")
        Lease()
        Mark("MCP physical path under junction protected")
        SaveTarget = OriginalDestination
        Directory.CreateDirectory(Home & "download")
        Dim Submitted = Await InvokeTool("pcl_request_download", FileArgs)
        Verify(CInt(Submitted("taskId")) > 0, "download submitted")
        For i = 1 To 250
            If File.Exists(SaveTarget) AndAlso Not HasDownloadingTask() Then Exit For
            Await Task.Delay(20)
        Next
        Verify(File.Exists(SaveTarget), "resource download")
        SaveTarget = Home & "download/conflict.zip"
        Dim Conflict = Await InvokeTool("pcl_request_download", FileArgs)
        File.WriteAllText(SaveTarget, "player")
        For i = 1 To 250
            If Not HasDownloadingTask() Then Exit For
            Await Task.Delay(20)
        Next
        Await Task.Delay(300)
        Verify(File.ReadAllText(SaveTarget) = "player" AndAlso Not Directory.EnumerateFiles(Home & "download", "*.pcltmp").Any(), "conflict")
        SaveTarget = Home & "download\cancel.zip"
        PerfProbe.DuringMerge = New TaskCompletionSource(Of Boolean)(TaskCreationOptions.RunContinuationsAsynchronously)
        Dim Cancelled = Await InvokeTool("pcl_request_download", FileArgs)
        Dim Merge = PerfProbe.DuringMerge.Task
        Verify(Await Task.WhenAny(Merge, Task.Delay(5000)) Is Merge, "download merge")
        LoaderTaskbar.ToList().Single(Function(t) t.Uuid = CInt(Cancelled("taskId"))).Cancel()
        Await Task.Delay(800)
        Verify(Not File.Exists(SaveTarget) AndAlso Not Directory.EnumerateFiles(Home & "download", "*.pcltmp").Any(), "cancel in merge")
        Dim Failed = Await WaitJob(Conflict, "failed")
        Verify(CBool(Failed("error")("retryable")) AndAlso Not Failed.ToString().Contains("conflict.zip"), "safe recoverable error")
        SaveTarget = Home & "download/retry.zip"
        Dim RetryKey = New With {.taskId = CInt(Failed("taskId"))}
        Allow = False
        Await InvokeTool("pcl_retry_task", RetryKey, True)
        Allow = True
        'Conflict 之后已有一个 Cancelled 任务。将原任务移到缓存边界，重试提交时它会被淘汰。
        For i = 1 To 126
            Dim Completed As New LoaderTask(Of Integer, Integer)("test", Sub(w) w.Progress = 1) With {.State = LoadState.Finished}
            McpTasks.Submitted(Completed)
        Next
        Await WaitJob(Await InvokeTool("pcl_retry_task", RetryKey))
        Dim Expired = Await InvokeTool("pcl_get_task", RetryKey, True)
        Verify(CStr(Expired("code")) = "UNKNOWN_TASK", "retry survived old cache eviction")
        Verify(File.Exists(SaveTarget), "failed task retried with confirmation")
        Mark("MCP structured IO error, retry reauthorization and fresh destination")
        Mark("MCP parallel installation refused, concurrent file preserved and merge cancelled")
        Mark("MCP mock catalog, read-only refusal, local approval, selection, game request and resource download")
        Await CheckInstanceTools(Instance, Id)
        Await CheckPackInstall()
        Await InvokeTool("pcl_open_page", New With {.page = "overview"}, True)
        Dim Opened = Await InvokeTool("pcl_open_page", New With {.page = "tasks"})
        Verify(CStr(Opened("status")) = "navigation_requested" AndAlso FrmMain.PageCurrent.Page = FormMain.PageType.TaskManager, "navigation")
        McInstanceListLoader.State = LoadState.Waiting
        Dim Incomplete = Home & "game\versions\incomplete\"
        Directory.CreateDirectory(Incomplete)
        File.WriteAllText(Incomplete & ".pclignore", "installing")
        File.WriteAllText(Incomplete & "incomplete.json", "{}")
        Dim Hidden = Home & "game\versions\hidden\"
        Directory.CreateDirectory(Hidden & "PCL")
        File.WriteAllText(Hidden & "hidden.json", "{}")
        File.WriteAllText(Hidden & "PCL\Setup.ini", "DisplayType:1" & vbCrLf)
        Dim Before = Await InvokeTool("pcl_status")
        Verify(CStr(Before("selectedId")) = Id, "selected before opening list")
        McInstanceSelected = New McInstance(Home & "game\versions\removed")
        Dim OriginalSelection = McInstanceSelected
        Dim ConfigPath = Home & "game\PCL.ini"
        Dim Prior = File.ReadAllText(ConfigPath)
        Dim Preview = Await InvokeTool("pcl_list_instances")
        Verify(Preview("items").Count = 8 AndAlso
            Preview("items").Any(Function(it) CStr(it("name")) = "kube-roundtrip-zip") AndAlso
            Preview("items").Any(Function(it) CStr(it("name")) = "kube-roundtrip-mrpack") AndAlso
            Preview("items").Any(Function(it) CStr(it("name")) = "direct-mr") AndAlso
            Preview("items").Any(Function(it) CStr(it("name")) = "local-cf") AndAlso Preview("items").Any(Function(it) CStr(it("instanceId")) = Id), "hidden or incomplete instance")
        Await InvokeTool("pcl_get_instance", Target)
        Verify(McInstanceSelected Is OriginalSelection AndAlso McInstanceListLoader.State = LoadState.Waiting AndAlso
               File.ReadAllText(ConfigPath) = Prior AndAlso File.Exists(Incomplete & ".pclignore"), "read only startup")
        Using Locked As New FileStream(Hidden & "PCL\Setup.ini", FileMode.Open, FileAccess.ReadWrite, FileShare.None)
            Dim WithLock = Await InvokeTool("pcl_list_instances")
            Verify(WithLock("items").Count = Preview("items").Count, "locked selection visibility")
        End Using
        Mark("MCP read-only startup preserved selection, PCL.ini, hidden instances and pending installation")
        Await InvokeTool("pcl_open_page", New With {.page = "overview", .instanceId = Id})
        Dim Managed = PageInstanceLeft.Instance
        Await InvokeTool("pcl_open_page", New With {.page = "manage_resourcepacks", .instanceId = Id})
        Verify(Managed Is PageInstanceLeft.Instance AndAlso FrmMain.PageCurrent.Page = FormMain.PageType.InstanceSetup, "same preview instance navigation")
        '验证常驻「整合包」标签：无 manifest 记录的普通实例也能通过 MCP 打开 manage_modpack
        Dim PlainFolder = Home & "game\versions\plain-mcp\"
        Directory.CreateDirectory(PlainFolder & "PCL")
        File.WriteAllText(PlainFolder & "plain-mcp.json", "{""id"":""plain-mcp"",""clientVersion"":""1.21.1"",""mainClass"":""test"",""libraries"":[]}")
        File.WriteAllText(PlainFolder & "PCL\Setup.ini", "VersionArgumentIndieV2:True" & vbCrLf)
        Dim PlainId = McpServer.InstanceId(PlainFolder)
        Dim PrevPage = FrmMain.PageCurrent
        Dim PrevLeft = PageInstanceLeft.Instance
        FrmMain.PageCurrent = FormMain.PageType.TaskManager
        FrmMain.PageStack.Clear()
        Dim PlainNav = Await InvokeTool("pcl_open_page", New With {.page = "manage_modpack", .instanceId = PlainId})
        Verify(CStr(PlainNav("status")) = "navigation_requested" AndAlso CStr(PlainNav("page")) = "manage_modpack", "open manage_modpack on unconverted instance")
        '验证第三方更新源 CustomUpdateUrl 的 MCP 查询与隐私边界（不泄漏完整查询串）
        Dim SecretUrl = Environment.GetEnvironmentVariable("BENCH_URL") & "/custom-pack-feed.json?token=should-not-leak"
        ModpackInfo.CreateFromInstance(PlainFolder, "Plain Pack", "1.0.0", "1.21.1", "", "", "Tester", "", SecretUrl, CancellationToken.None)
        Dim CustomPack = Await InvokeTool("pcl_get_modpack", New With {.instanceId = PlainId})
        Verify(CBool(CustomPack("hasCustomUpdateUrl")) AndAlso CBool(CustomPack("canCheckUpdates")) AndAlso
               CStr(CustomPack("customUpdateHost")) = "127.0.0.1" AndAlso Not CustomPack.ToString().Contains("should-not-leak"), "custom modpack metadata privacy")
        Dim CustomUpd = Await InvokeTool("pcl_check_modpack_updates", New With {.instanceId = PlainId})
        Verify(CStr(CustomUpd("source")) = "custom" AndAlso CStr(CustomUpd("recommendedVersion")) = "2.0.0" AndAlso
               CStr(CustomUpd("feedKind")) = "JsonManifest" AndAlso Not CBool(CustomUpd("isDirectArchive")), "custom modpack update check")
        Directory.Delete(PlainFolder, True)
        PageInstanceLeft.Instance = PrevLeft
        FrmMain.PageCurrent = PrevPage
        Mark("MCP always-visible manage_modpack and custom update source OK")
        Mark("MCP same-instance navigation before global list load")
        Dim Second As New McpServer("1", Function(a, b, t) New JObject)
        Second.Restore()
        Verify(Not Second.Running, "busy port")
        Second.Shutdown()
        '导航到实例时右侧切页动画可能已经卸载设置页。先在测试窗口恢复它，确保开关触发真实的 Change 事件。
        AniStop("PageLeft PageChange")
        FrmMain.PageRight = SettingsPage
        If FrmMain.PanMainRight.Child IsNot SettingsPage Then FrmMain.PanMainRight.Child = SettingsPage
        For Attempt = 1 To 100
            If SettingsPage.CheckMcp.IsLoaded Then Exit For
            Await Task.Delay(20)
        Next
        Verify(SettingsPage.CheckMcp.IsLoaded, "restore MCP settings after navigation")
        SettingsPage.CheckMcp.SetChecked(False, True)
        Verify(Not ModMcp.Interactive AndAlso Not ModMcp.Server.Running, "stop " & SettingsPage.CheckMcp.IsLoaded & " " & ModMcp.Server.Status)
        SettingsPage.CheckMcp.SetChecked(True, True)
        Verify(ModMcp.Server.Key <> Key, "rotate")
        Await Send("ping", Expected:=401)
        Key = ModMcp.Server.Key
        ModMcp.Server.Shutdown()
        Dim CurrentFile = Directory.GetFiles(Home & "PCL Aurora/MCP", "*.key").Single()
        Dim LegacyFile = Path.Combine(Directory.CreateDirectory(Home & "PCL Reborn/MCP").FullName, Path.GetFileName(CurrentFile))
        File.Move(CurrentFile, LegacyFile)
        Dim Restarted As New McpServer("1", Function(a, b, t) New JObject)
        Restarted.Restore()
        Verify(Restarted.Running AndAlso Restarted.Key = Key, "persist")
        Verify(File.Exists(CurrentFile) AndAlso Not File.Exists(LegacyFile), "Aurora key migration")
        File.Copy(CurrentFile, LegacyFile)
        Await Send("ping")
        Restarted.Disable()
        Verify(Not File.Exists(CurrentFile) AndAlso Not File.Exists(LegacyFile), "both key files revoked")
        Mark("Aurora MCP configuration, legacy key migration and revocation")
        Mark("MCP navigation, occupied port, disable, revoke, restart")
    End Function

    Friend LastTrialFolder As String
    Friend Function TrialWindow(Folder As String, Requested As String, Info As ModpackInfo, Token As CancellationToken) As JObject
        LastTrialFolder = Folder
        If Environment.GetEnvironmentVariable("PCL_PERF_MCP_JAVA") <> "1" Then
            Return JObject.FromObject(New With {.launch = If(Requested = "world", "world_entered", If(Requested = "menu", "menu_ready", "window_ready")),
                .passed = True, .menu = If(Requested = "launch", "not_requested", "reached"),
                .world = If(Requested = "world", "entered", "not_requested"), .worldCreated = Requested = "world"})
        End If
        Dim Java = Environment.GetEnvironmentVariable("PCL_TRIAL_JAVA")
        Dim Run = Function(Mode As String, Cancel As CancellationToken)
                      Dim Root = Directory.CreateDirectory(Path.Combine(Folder, "probe-" & Mode)).FullName
                      Return McpTrial.Launch(Java, Root, "TrialClient", {"-cp", Home, "TrialClient", Mode, "test space"}, Requested, Info, Cancel)
                  End Function
        If Requested = "menu" Then
            For Each Mode In {"loader", "closed-report"}
                Dim Failed = Run(Mode, Token)
                Verify(CStr(Failed("launch")) = If(Mode = "loader", "loader_error", "exited_early") AndAlso
                       CStr(Failed("diagnosis")("code")) = "MOD_DEPENDENCY" AndAlso CStr(Failed("menu")) = "unverified" AndAlso
                       Not CBool(Failed("passed")) AndAlso Not Failed.ToString().Contains("private-token"), "loader error " & Failed.ToString())
            Next
            Dim HelperId = Integer.Parse(File.ReadAllText(Path.Combine(Folder, "probe-loader", "helper")))
            Try
                Using Child = Process.GetProcessById(HelperId)
                    Verify(Child.WaitForExit(1500), "trial java child still running")
                End Using
            Catch ex As ArgumentException
                ' 已退出，进程句柄已关闭。
            End Try
            Mark("MCP trial Java helper cleanup")
            Dim Warning = Run("warning", Token)
            Verify(CStr(Warning("launch")) = "unverified" AndAlso CStr(Warning("menu")) = "unverified", "warning is not a loader failure")
            Mark("MCP NeoForge warning vs loading failure with open screen or clean exit")
        End If
        If Requested = "world" Then
            Dim Broken = Run("broken-world", Token)
            Verify(CStr(Broken("launch")) = "client_error" AndAlso CStr(Broken("diagnosis")("code")) = "WORLD_GENERATION" AndAlso
                Not CBool(Broken("passed")) AndAlso Not Broken.ToString().Contains("private-token"), "game-side exception " & Broken.ToString())
            Dim OtherDialog = Run("unknown-dialog", Token)
            Verify(Not CBool(OtherDialog("passed")) AndAlso Not CBool(OtherDialog("experimentalConfirmed")) AndAlso
                   Not CBool(OtherDialog("worldCreated")), "unrelated prompt")
            Mark("MCP world creation error isolated from unsupported UI and redacted")
        End If
        If Requested <> "launch" Then
            Dim Tested = Run(Requested, Token)
            Verify(CStr(Tested("titleScreen")) = "subclass", "custom title screen " & Tested.ToString())
            Verify(CBool(Tested("experimentalConfirmed")) = (Requested = "world"), "experimental creation prompt")
            Return Tested
        End If
        Dim Early = Run("early", Token)
        Verify(CStr(Early("launch")) = "exited_early" AndAlso CStr(Early("diagnosis")("code")) = "EARLY_CLOSE", "early exit")
        Info.Files.Add(New ModpackFile With {.Path = "mods/port.jar", .ModIds = {"secondary"}})
        Dim Crash = Run("crash", Token)
        Verify(CStr(Crash("diagnosis")("code")) = "MIXIN_FAILURE" AndAlso CStr(Crash("diagnosis")("source")) = "crash_report" AndAlso
            CStr(Crash("diagnosis")("relatedMods")(0)) = "support.jar" AndAlso Crash("diagnosis")("relatedMods").Count = 1 AndAlso
            Not Crash.ToString().Contains("private-token") AndAlso
            Not Crash.ToString().Contains("probe-crash"), "sanitized crash report " & Crash.ToString())
        Info.Files.Add(New ModpackFile With {.Path = "mods/event-source.jar", .ModIds = {"support", "dispatch_primary"}})
        Dim InitFailure = Run("init", Token)
        Verify(CStr(InitFailure("diagnosis")("code")) = "MOD_ENTRYPOINT" AndAlso
               CStr(InitFailure("diagnosis")("source")) = "crash_report" AndAlso
               InitFailure("diagnosis")("relatedMods").Any(Function(f) CStr(f) = "event-source.jar") AndAlso
               Not InitFailure.ToString().Contains("private-token"), "initializer crash takes precedence over console warning")
        Dim Dispatch = Run("dispatch", Token)
        Verify(CStr(Dispatch("diagnosis")("code")) = "MOD_ENTRYPOINT" AndAlso
               Dispatch("diagnosis")("relatedMods").Any(Function(f) CStr(f) = "event-source.jar") AndAlso
               Not Dispatch.ToString().Contains("private-token"), "mod event crash attribution")
        Dim Linkage = Run("dispatch-linkage", Token)
        Verify(CStr(Linkage("diagnosis")("code")) = "CLASS_LINKAGE" AndAlso
               CStr(Linkage("diagnosis")("source")) = "game_log" AndAlso
               Linkage("diagnosis")("relatedMods").Count = 1 AndAlso
               CStr(Linkage("diagnosis")("relatedMods")(0)) = "event-source.jar" AndAlso
               Not Linkage.ToString().Contains("private-token"), "first NeoForge event linkage failure " & Linkage.ToString())
        Dim Direct = Run("dispatch-direct", Token)
        Verify(CStr(Direct("diagnosis")("code")) = "MOD_ENTRYPOINT" AndAlso
               Direct("diagnosis")("relatedMods").Count = 1 AndAlso
               CStr(Direct("diagnosis")("relatedMods")(0)) = "port.jar", "explicit dispatch before suppressed errors")
        Dim Wrapped = Run("dispatch-wrapped", Token)
        Verify(CStr(Wrapped("diagnosis")("code")) = "CLASS_LINKAGE" AndAlso
               Wrapped("diagnosis")("relatedMods").Count = 1 AndAlso
               CStr(Wrapped("diagnosis")("relatedMods")(0)) = "event-source.jar", "wrapped linkage error")
        Dim Unmapped = Run("dispatch-unmapped", Token)
        Verify(CStr(Unmapped("diagnosis")("code")) = "CLASS_LINKAGE" AndAlso
               Unmapped("diagnosis")("relatedMods").Count = 0, "unmapped first dispatch must not implicate later Mods")
        Dim Registry = Run("dispatch-registry", Token)
        Verify(CStr(Registry("diagnosis")("code")) = "MOD_ENTRYPOINT" AndAlso
               Registry("diagnosis")("relatedMods").Count = 1 AndAlso
               CStr(Registry("diagnosis")("relatedMods")(0)) = "event-source.jar", "registry failure attribution")
        Dim Oom = Run("oom", Token)
        Verify(CStr(Oom("diagnosis")("code")) = "OUT_OF_MEMORY" AndAlso Not Oom.ToString().Contains("private-token"), "sanitized console diagnosis")
        Mark("MCP Java crash analysis, known Mod attribution and private log redaction")
        Using Deadline As New CancellationTokenSource(2200)
            Try
                Run("cancel", Deadline.Token)
                Throw New Exception("should cancel")
            Catch ex As OperationCanceledException
            End Try
        End Using
        Dim TimedOut = Run("timeout", Token)
        Verify(CStr(TimedOut("diagnosis")("code")) = "TEST_TIMEOUT" AndAlso Not CBool(TimedOut("passed")), "timeout not verified")
        Dim Outcome = Run("ready", Token)
        For Each Mode In {"cancel", "timeout", "ready"}
            Dim Id = Integer.Parse(File.ReadAllText(Path.Combine(Folder, "probe-" & Mode, Mode)))
            Try
                Using Child = Process.GetProcessById(Id)
                    Verify(Child.HasExited, "child process left running")
                End Using
            Catch ex As ArgumentException
                '进程已退出。
            End Try
        Next
        Verify(CStr(Outcome("launch")) = "window_ready" AndAlso CStr(Outcome("menu")) = "not_requested", "real Java sample " & Outcome.ToString())
        Mark("MCP Java sample window, offline environment, early exit, timeout and cancellation cleanup")
        Return Outcome
    End Function

    Friend Function Staged(Item As ResourceVersion, Location As String) As NetFile
        Dim Local = New ResourceVersion With {.DownloadUrls = New List(Of String) From {Environment.GetEnvironmentVariable("BENCH_URL") & "/" & Item.FileName},
            .Hash = Item.Hash, .Size = Item.Size, .FileName = Item.FileName}
        Return Local.ToNetFile(Location)
    End Function

    Private Async Function WaitJob(Result As JObject, Optional Expected As String = "finished") As Task(Of JObject)
        Dim Progress As JObject = Nothing
        For i = 1 To 1100
            Await Task.Delay(40)
            Progress = Await InvokeTool("pcl_get_task", New With {.taskId = CInt(Result("taskId"))})
            If {"finished", "failed", "canceled"}.Contains(CStr(Progress("state"))) AndAlso Not McInstanceLock.IsAnyLocked Then Exit For
        Next
        Verify(CStr(Progress("state")) = Expected, "job terminal " & Progress.ToString())
        Await Task.Delay(110)
        Return Progress
    End Function

    Private Async Function CheckChanges(Instance As McInstance, Id As String) As Task
        Dim Root = Instance.PathVersion
        Dim Source = File.ReadAllText(Root & "PCL/Modpack/manifest.json")
        Dim Json = File.ReadAllText(Instance.GetJsonPath())
        Dim Legacy As New McVersion("1.12.2")
        Legacy.ModLoaderVersions.Add(ModLoaders.Forge, "14.23.5.2860")
        Dim Mods = McpContent.Mods(Home & "legacy", Legacy, CancellationToken.None)
        Dim LegacyReport As New ModRelationReport(Mods, "1.12.2", ModLoaders.Forge, CancellationToken.None, checkDuplicates:=True)
        Verify(LegacyReport.FileCount = 2 AndAlso LegacyReport.Rows.Any(Function(r) r.Group = ModRelationGroup.Conflict), "duplicate ID")
        Mark("MCP legacy Forge duplicate ID across root and version folder")
        Dim Index As New McpChanges(Root)
        Directory.CreateDirectory(Root & "global_data_packs")
        File.Copy(Root & "datapacks/rain.zip", Root & "global_data_packs/rain.zip")
        Try
            Index.Read("datapack", "rain.zip")
            Throw New Exception("ambiguous datapack accepted")
        Catch ex As McpToolException
        End Try
        File.Move(Root & "global_data_packs/rain.zip", Root & "global_data_packs/sky.zip")
        Verify(McpChanges.Relative("datapack", "sky2.zip", Index.Read("datapack", "sky.zip")) = "global_data_packs/sky2.zip", "data folder")
        Mark("MCP global data pack target, ambiguous file refusal")
        Dim Change = New With {.instanceId = Id, .gameVersion = "1.21.1", .loader = "Fabric", .loaderVersion = "0.16.10"}
        Await WaitJob(Await InvokeTool("pcl_install_loader", Change))
        Verify(File.ReadAllText(Instance.GetJsonPath()).Contains("fabric-loader:0.16.10") AndAlso File.Exists(Root & "mods/support.jar"), "modify existing")
        Dim BackupId = CStr((Await InvokeTool("pcl_get_instance", New With {.instanceId = Id}))("instanceBackupId"))
        Await WaitJob(Await InvokeTool("pcl_rollback", New With {.instanceId = Id, .scope = "instance", .backupId = BackupId}))
        Verify(File.ReadAllText(Instance.GetJsonPath()) = Json, "restore existing loader")
        Mark("MCP existing instance loader change and restore without changing resource files")
        Dim Install = New With {.instanceId = Id, .platform = "Modrinth", .projectId = "parent", .versionId = "parent1", .kind = "mod"}
        Dim Pair = New With {.instanceId = Id, .items = {
            New With {.platform = "Modrinth", .projectId = "parent", .versionId = "parent1", .kind = "mod"},
            New With {.platform = "Modrinth", .projectId = "partner", .versionId = "partner1", .kind = "mod"}}}
        Dim Combined = Await InvokeTool("pcl_plan_batch_install", Pair)
        Verify(Combined("files").Count = 4 AndAlso Combined("files").Where(Function(f) CStr(f("projectId")) = "middle").Count() = 1, "shared dependencies")
        Dim Clash = JObject.FromObject(Pair)
        Clash("items")(1)("projectId") = "middle"
        Clash("items")(1)("versionId") = "middle2"
        Dim Rejected = Await InvokeTool("pcl_plan_batch_install", Clash, True)
        Verify(CStr(Rejected("code")) = "DEPENDENCY_CONFLICT", "mutually incompatible pins")
        Clash("items")(1)("url") = "http://localhost/"
        Dim Malformed = Await Send("tools/call", New JObject From {{"name", "pcl_plan_batch_install"}, {"arguments", Clash}})
        Verify(CInt(Malformed("error")("code")) = -32602, "unsupported nested argument")
        Mark("MCP shared transitive dependency, conflicting pins and nested schema")
        Dim Preview = Await InvokeTool("pcl_plan_install", Install)
        Verify(Preview("files").Count = 3 AndAlso Not File.Exists(Root & "mods/parent-1.jar"), "dependency preview")
        Await InvokeTool("pcl_plan_install", New With {.instanceId = Id, .platform = "Modrinth", .projectId = "broken", .versionId = "broken1", .kind = "mod"}, True)
        Await WaitJob(Await InvokeTool("pcl_request_download",
            New With {.instanceId = Id, .platform = "Modrinth", .projectId = "parent", .versionId = "parent1"}))
        Verify(File.Exists(Root & "mods/parent-1.jar") AndAlso File.Exists(Root & "mods/middle-1.jar") AndAlso
            File.Exists(Root & "mods/P7dR8mSH-1.jar") AndAlso Not File.Exists(Root & "mods/middle-2.jar"), "required closure")
        Mark("MCP pinned transitive dependencies, Fabric API, cycle, missing version and optional filtering")
        Await CheckBatch(Id, Root)
        Dim Update = New With {.instanceId = Id, .platform = "Modrinth", .kind = "mod", .file = "parent-1.jar"}
        Dim Plan = Await InvokeTool("pcl_plan_update", Update)
        Verify(Plan("files").Count = 1 AndAlso CStr(Plan("files")(0)("file")) = "parent-2.jar", "matched upgrade")
        Dim Apply = New With {.planId = CStr(Plan("planId"))}
        Await WaitJob(Await InvokeTool("pcl_apply_plan", Apply))
        Await InvokeTool("pcl_apply_plan", Apply, True)
        Verify(Not File.Exists(Root & "mods/parent-1.jar") AndAlso File.Exists(Root & "mods/parent-2.jar"), "update")
        BackupId = CStr((Await InvokeTool("pcl_get_instance", New With {.instanceId = Id}))("instanceBackupId"))
        Await WaitJob(Await InvokeTool("pcl_rollback", New With {.instanceId = Id, .scope = "instance", .backupId = BackupId}))
        Verify(File.Exists(Root & "mods/parent-1.jar") AndAlso Not File.Exists(Root & "mods/parent-2.jar") AndAlso
            File.ReadAllText(Root & "PCL/Modpack/manifest.json") = Source, "resource rollback and pack record")
        Mark("MCP fingerprint upgrade plan, once-only apply, retained dependencies and resource rollback")
        Dim Bad = Await WaitJob(Await InvokeTool("pcl_install_resource", New With {.instanceId = Id, .platform = "Modrinth",
            .projectId = "needsnew", .versionId = "needsnew1", .kind = "mod"}), "failed")
        Verify(CStr(Bad("error")("code")) = "DEPENDENCY_CONFLICT" AndAlso Not CBool(Bad("error")("retryable")), "structured conflict " & Bad.ToString())
        Await InvokeTool("pcl_retry_task", New With {.taskId = CInt(Bad("taskId"))}, True)
        Verify(Not File.Exists(Root & "mods/needsnew-1.jar") AndAlso File.Exists(Root & "mods/middle-1.jar"), "version mismatch")
        Mark("MCP installed dependency version rejected without partial install")
        Await InvokeTool("pcl_update_modpack", New With {.instanceId = Id, .versionId = "first"}, True)
        Dim updatedPack = Await WaitJob(Await InvokeTool("pcl_update_modpack", New With {.instanceId = Id, .versionId = "next"}))
        Verify(CInt(updatedPack("download")("finished")) > 0 AndAlso CInt(updatedPack("installation")("completed")) > 0,
               "MCP update progress")
        Verify(File.Exists(Root & "config/pack-new.toml") AndAlso Not File.Exists(Root & "resourcepacks/demo.zip"), "pack upgrade")
        BackupId = CStr((Await InvokeTool("pcl_get_instance", New With {.instanceId = Id}))("modpackBackupId"))
        Await WaitJob(Await InvokeTool("pcl_rollback", New With {.instanceId = Id, .scope = "modpack", .backupId = BackupId}))
        Verify(Not File.Exists(Root & "config/pack-new.toml") AndAlso File.Exists(Root & "resourcepacks/demo.zip") AndAlso
            File.ReadAllText(Root & "PCL/Modpack/manifest.json") = Source, "pack rollback")
        Mark("MCP linked modpack update and separate rollback")
        Dim LocalUpdate = New With {.instanceId = Id, .source = "local"}
        For Each Field In {"path", "versionId"}
            Dim Invalid = JObject.FromObject(LocalUpdate)
            Invalid(Field) = "next"
            Dim Refused = Await Send("tools/call", New JObject From {{"name", "pcl_update_modpack"}, {"arguments", Invalid}})
            Verify(CInt(Refused("error")("code")) = -32602, "invalid local option " & Field)
        Next
        LocalPack = Nothing
        Dim Abandoned = Await InvokeTool("pcl_update_modpack", LocalUpdate, True)
        Verify(CStr(Abandoned("code")) = "USER_CANCELED" AndAlso File.ReadAllText(Root & "PCL/Modpack/manifest.json") = Source, "abandoned picker")
        LocalPack = Home & "safe.zip"
        Dim Wrong = Await WaitJob(Await InvokeTool("pcl_update_modpack", LocalUpdate), "failed")
        Verify(CStr(Wrong("error")("code")) = "INVALID_CONTENT" AndAlso File.ReadAllText(Root & "PCL/Modpack/manifest.json") = Source, "wrong format")
        LocalPack = Home & "blocked-update.mrpack"
        Dim Blocked = Await WaitJob(Await InvokeTool("pcl_update_modpack", LocalUpdate), "failed")
        Verify(CStr(Blocked("error")("code")) = "UNSUPPORTED_SOURCE" AndAlso Not File.Exists(Root & "mods/blocked.jar"), "untrusted actual download")
        LocalPack = Home & "local-update.mrpack"
        File.WriteAllText(Root & "options.txt", "key.jump:player")
        Dim LocalResult = Await WaitJob(Await InvokeTool("pcl_update_modpack", LocalUpdate))
        Verify(CStr(LocalResult("result")("source")) = "local" AndAlso Not CBool(LocalResult("result")("platformLinked")) AndAlso
            ModpackInfo.Load(Root).Source Is Nothing AndAlso File.Exists(Root & "config/pack-new.toml") AndAlso
            File.ReadAllText(Root & "options.txt") = "key.jump:player" AndAlso Not File.Exists(Root & "resourcepacks/demo.zip") AndAlso
            File.Exists(Root & "mods/support.jar") AndAlso File.Exists(LocalPack), "local diff update")
        Await WaitJob(Await InvokeTool("pcl_rollback", New With {.instanceId = Id, .scope = "modpack", .backupId = CStr(LocalResult("result")("backupId"))}))
        Verify(File.ReadAllText(Root & "PCL/Modpack/manifest.json") = Source AndAlso File.Exists(Root & "resourcepacks/demo.zip") AndAlso
            Not File.Exists(Root & "config/pack-new.toml"), "local diff rollback")
        Mark("MCP local archive picker cancellation, format, diff, preservation, source and rollback")
        Dim Requests = {"resourcepack", "datapack", "shader"}.Select(Function(k) New With {.platform = "Modrinth", .kind = k,
            .file = "mr-" & k & ".zip", .projectId = "audit" & k}).ToArray()
        Dim All = Await InvokeTool("pcl_plan_batch_update", New With {.instanceId = Id, .items = Requests})
        Verify(All("files").Count = 3, "three upgrades in one plan")
        Await WaitJob(Await InvokeTool("pcl_apply_plan", New With {.planId = CStr(All("planId"))}))
        For Each Kind In {"resourcepack", "datapack", "shader"}
            Dim Name = "mr-" & Kind & ".zip"
            Dim Folder = Path.Combine(Root, McpChanges.Folder(Kind))
            Verify(All("files").Any(Function(f) CStr(f("file")) = Name AndAlso CStr(f("sourceFile")) = Kind & "-v2.zip"), "keep selection")
            Verify(File.ReadAllBytes(Path.Combine(Folder, Name)).SequenceEqual(File.ReadAllBytes(Home & Kind & "-v2.zip")), "archive update")
            Mark("MCP " & Kind & " upgrade retains game selection")
        Next
        BackupId = CStr((Await InvokeTool("pcl_get_instance", New With {.instanceId = Id}))("instanceBackupId"))
        Await WaitJob(Await InvokeTool("pcl_rollback", New With {.instanceId = Id, .scope = "instance", .backupId = BackupId}))
        For Each Item In Requests
            Verify(File.ReadAllBytes(Path.Combine(Root, McpChanges.Folder(Item.kind), Item.file)).
                SequenceEqual(File.ReadAllBytes(Home & Item.file)), "batch rollback " & Item.kind)
        Next
        Mark("MCP whole batch rollback restores all three original archives")
    End Function

    Private Async Function CheckBatch(Id As String, Root As String) As Task
        Dim Scan = Await InvokeTool("pcl_check_resource_updates", New With {.instanceId = Id, .platform = "Modrinth", .kind = "mod"})
        Dim Row = Scan("items").OfType(Of JObject)().First(Function(r) CStr(r("file")) = "parent-1.jar")
        Verify(CStr(Row("status")) = "available" AndAlso CStr(Row("planItem")("versionId")) = "parent2", "hash scan " & Row.ToString())
        Dim CfScan = Await InvokeTool("pcl_check_resource_updates", New With {.instanceId = Id, .platform = "CurseForge", .kind = "mod"})
        Verify(CfScan("items").Any(Function(r) CStr(r("file")) = "cfapi-1.jar" AndAlso CStr(r("status")) = "current"), "CF hash match")
        Dim Cross = New JObject From {{"instanceId", Id}, {"items", New JArray(Row("planItem"), JObject.FromObject(
            New With {.platform = "CurseForge", .projectId = "939", .kind = "mod", .file = "middle-1.jar", .versionId = "93902"}))}}
        Dim Conflict = Await InvokeTool("pcl_plan_batch_update", Cross, True)
        Verify(CStr(Conflict("code")) = "DEPENDENCY_CONFLICT", "cross-platform pin " & Conflict.ToString())
        Mark("MCP CF fingerprint verification and cross-platform pinned dependency protection")
        Dim Small = Await InvokeTool("pcl_check_resource_updates", New With {.instanceId = Id, .platform = "Modrinth", .limit = 1})
        Verify(CInt(Small("nextOffset")) = 1, "scan pagination")
        Dim Partner = New With {.platform = "Modrinth", .projectId = "partner", .versionId = "partner1", .kind = "mod"}
        Dim Slow = New With {.platform = "Modrinth", .projectId = "slow", .versionId = "slow1", .kind = "mod"}
        Dim Duplicate = Await InvokeTool("pcl_plan_batch_install", New With {.instanceId = Id, .items = {Partner, Partner}}, True)
        Verify(CStr(Duplicate("code")) = "DUPLICATE_TARGET", "duplicate")
        Dim Mixed = Await InvokeTool("pcl_plan_batch_install", New With {.instanceId = Id, .items = {
            Partner, New With {.platform = "Modrinth", .projectId = "needsnew", .versionId = "needsnew1", .kind = "mod"}}})
        Dim Failure = Await WaitJob(Await InvokeTool("pcl_apply_plan", New With {.planId = CStr(Mixed("planId"))}), "failed")
        Verify(CStr(Failure("error")("code")) = "DEPENDENCY_CONFLICT" AndAlso Not File.Exists(Root & "mods/partner-1.jar"), "all or nothing")
        Dim Batch = Await InvokeTool("pcl_plan_batch_install", New With {.instanceId = Id, .items = {Partner, Slow}})
        Verify(Batch("files").Count = 2, "installed transitive dependency")
        Dim Started = Await InvokeTool("pcl_apply_plan", New With {.planId = CStr(Batch("planId"))})
        Dim TaskKey = New With {.taskId = CInt(Started("taskId"))}
        Await Task.Delay(120)
        Dim Stopping = Await InvokeTool("pcl_cancel_task", TaskKey)
        Verify({"canceling", "canceled"}.Contains(CStr(Stopping("state"))), "cancel request")
        Await WaitJob(Started, "canceled")
        Verify(Not File.Exists(Root & "mods/partner-1.jar") AndAlso Not File.Exists(Root & "mods/slow-1.jar"), "clean cancel")
        Dim Repeated = Await InvokeTool("pcl_retry_task", TaskKey)
        Verify(CInt(Repeated("retryOf")) = TaskKey.taskId AndAlso CInt(Repeated("taskId")) <> TaskKey.taskId, "retry id")
        Await WaitJob(Repeated)
        Verify(File.Exists(Root & "mods/partner-1.jar") AndAlso File.Exists(Root & "mods/slow-1.jar"), "retry batch")
        Await InvokeTool("pcl_retry_task", TaskKey, True)
        Await InvokeTool("pcl_cancel_task", New With {.taskId = CInt(Repeated("taskId"))}, True)
        Mark("MCP paginated scan, batch plan, cancellation, no partial files, fresh retry, duplicate retry rejected")
    End Function

    Friend Sub Catalogs()
        DlFabricListLoader.Output = New DlFabricListResult With {.Value = JObject.FromObject(New With {
            .game = {New With {.version = "1.21.1"}}, .loader = {New With {.version = "0.17.0"}, New With {.version = "0.16.10"}, New With {.version = "0.4.8+build.155"}}})}
        DlNeoForgeListLoader.Output = New DlNeoForgeListResult With {
            .Value = New List(Of DlNeoForgeListEntry) From {New DlNeoForgeListEntry("21.1.13"), New DlNeoForgeListEntry("21.2.14")}}
        DlLiteLoaderListLoader.Output = New DlLiteLoaderListResult With {
            .Value = New List(Of DlLiteLoaderListEntry) From {
                New DlLiteLoaderListEntry With {.Inherit = "1.12.2", .JsonToken = JObject.FromObject(New With {.version = "1.12.2-SNAPSHOT"})}}}
    End Sub

    Friend Function ForgeList() As List(Of DlForgeVersionEntry)
        Return New List(Of DlForgeVersionEntry) From {
            New DlForgeVersionEntry("52.0.2", Nothing, "1.21.1") With {.Category = "installer"},
            New DlForgeVersionEntry("52.0.1", Nothing, "1.21.1") With {.Category = "universal"}}
    End Function

    Private Async Function CheckInstanceTools(Instance As McInstance, Id As String) As Task
        For Each Pair In {("Forge", "52.0.2"), ("NeoForge", "21.1.13"), ("Fabric", "0.16.10"), ("LiteLoader", "1.12.2-SNAPSHOT")}
            Dim Game = If(Pair.Item1 = "LiteLoader", "1.12.2", "1.21.1")
            Dim Choices = Await InvokeTool("pcl_list_loader_versions", New With {.gameVersion = Game, .loader = Pair.Item1, .limit = 1, .offset = If(Pair.Item1 = "Fabric", 1, 0)})
            Verify(Choices("items").Count = 1 AndAlso CStr(Choices("items")(0)("loaderVersion")) = Pair.Item2, "loader catalog " & Pair.Item1)
        Next
        Dim LoaderArgs = New With {.gameVersion = "1.21.1", .loader = "Fabric", .loaderVersion = "0.16.10"}
        Await InvokeTool("pcl_install_loader", New With {.gameVersion = "1.21.1", .loader = "Fabric", .loaderVersion = "0.16"}, True)
        Allow = False
        Await InvokeTool("pcl_install_loader", LoaderArgs, True)
        Allow = True
        Dim Installed = Await InvokeTool("pcl_install_loader", LoaderArgs)
        Dim Folder = Path.Combine(Home, "game", "versions", "1.21.1-Fabric_0.16.10")
        For i = 1 To 400
            If Not ModpackManager.IsInstalling(Folder) Then Exit For
            Await Task.Delay(20)
        Next
        Verify(CInt(Installed("taskId")) > 0 AndAlso File.Exists(Path.Combine(Folder, "1.21.1-Fabric_0.16.10.jar")) AndAlso
            File.ReadAllText(Path.Combine(Folder, "1.21.1-Fabric_0.16.10.json")).Contains("fabric-loader:0.16.10") AndAlso
            Configs.McInstallManifest.Get(New McInstance(Folder).Config).Components.ModLoaderVersions(ModLoaders.Fabric) = "0.16.10", "Fabric installation")
        Await InvokeTool("pcl_install_loader", LoaderArgs, True)
        Mark("MCP four loader catalogs, exact Fabric installation, manifest, refusal and no overwrite")

        Dim JsonPath = Instance.GetJsonPath()
        Dim Vanilla = File.ReadAllText(JsonPath)
        Dim FabricJson = JObject.Parse(Vanilla)
        FabricJson("libraries") = New JArray(New JObject From {{"name", "net.fabricmc:fabric-loader:0.4.8+build.155"}})
        File.WriteAllText(JsonPath, FabricJson.ToString())
        For Each Name In {"support.jar", "addon.jar", "child.jar"}
            File.Copy(Home & Name, Path.Combine(Instance.PathVersion, "mods", Name))
        Next
        Dim Warnings = Await InvokeTool("pcl_check_mod_relations", New With {.instanceId = Id, .group = "warning"})
        Verify(Warnings("items").Any(Function(r) CStr(r("title")).Contains("missing")), "missing dependency")
        Dim Impact = Await InvokeTool("pcl_get_mod_impact", New With {.instanceId = Id, .file = "support.jar"})
        Verify(Impact("items").Select(Function(v) CStr(v)).SequenceEqual({"addon.jar", "child.jar"}), "transitive impact")
        Await InvokeTool("pcl_get_mod_impact", New With {.instanceId = Id, .file = "unknown.jar"}, True)
        Dim BadPath = Await Send("tools/call", JObject.FromObject(New With {.name = "pcl_get_mod_impact", .arguments = New With {.instanceId = Id, .file = "..\some.jar"}}))
        Verify(CInt(BadPath("error")("code")) = -32602, "impact path")
        Mark("MCP missing required mod, transitive impact, file name boundary")

        Dim Locations As New Dictionary(Of String, String) From {
            {"mod", "mods"}, {"datapack", "datapacks"}, {"resourcepack", "resourcepacks"}, {"shader", "shaderpacks"}}
        For Each Pair In Locations
            For Each Source In {"Modrinth", "CurseForge"}
                Dim Hits = Await InvokeTool("pcl_search_resources", New With {.platform = Source, .kind = Pair.Key, .query = "Audit" & Pair.Key})
                Dim ProjectKey = CStr(Hits("items")(0)("projectId"))
                Dim Files = Await InvokeTool("pcl_list_resource_versions", New With {.platform = Source, .projectId = ProjectKey})
                Dim Version = Files("items").OfType(Of JObject)().First(Function(v) CStr(v("versionId")).StartsWith("rel") OrElse Source = "CurseForge")
                Verify(CStr(Version("file")).StartsWith(If(Source = "Modrinth", "mr-", "cf-")), "primary file")
                Dim Params = New With {.instanceId = Id, .platform = Source, .projectId = ProjectKey, .versionId = CStr(Version("versionId")), .kind = Pair.Key}
                Dim Target = Path.Combine(Instance.PathVersion, Pair.Value, CStr(Version("file")))
                If Pair.Key = "mod" Then
                    Allow = False
                    Await InvokeTool("pcl_install_resource", Params, True)
                    Allow = True
                    Verify(Not File.Exists(Target), "declined install")
                    Instance.Version.ModLoaderVersions(ModLoaders.Fabric) = "0.16.10"
                    File.WriteAllText(JsonPath, Vanilla)
                    Await InvokeTool("pcl_install_resource", Params, True)
                    File.WriteAllText(JsonPath, FabricJson.ToString())
                    If Source = "Modrinth" Then
                        For Each InvalidId In {"quiltOnly", "ambiguous", "wrongProject"}
                            Await InvokeTool("pcl_install_resource", New With {.instanceId = Id, .platform = Source,
                                .projectId = ProjectKey, .versionId = InvalidId, .kind = Pair.Key}, True)
                        Next
                    End If
                ElseIf Pair.Key = "shader" AndAlso Source = "Modrinth" Then
                    Await InvokeTool("pcl_install_resource", New With {.instanceId = Id, .platform = Source,
                        .projectId = ProjectKey, .versionId = "badShader", .kind = Pair.Key})
                    For i = 1 To 250
                        If ModpackManager.ResourceDownloads.IsEmpty Then Exit For
                        Await Task.Delay(20)
                    Next
                    Verify(ModpackManager.ResourceDownloads.IsEmpty AndAlso Not File.Exists(Path.Combine(Instance.PathVersion, Pair.Value, "invalid.zip")), "invalid shader")
                    Mark("MCP unsupported loader, mismatched project, primary file, stale cache and invalid pack rejected")
                End If
                If Pair.Key = "resourcepack" AndAlso Source = "CurseForge" Then
                    '下载已批准，玩家在提交前启动了同一实例。
                    Dim Original = McLaunchLoader
                    Await InvokeTool("pcl_install_resource", Params)
                    Try
                        McLaunchLoader = New LoaderTask(Of McLaunchOptions, Object)("busy", Sub() Thread.Sleep(1)) With {.State = LoadState.Loading}
                        For i = 1 To 250
                            If ModpackManager.ResourceDownloads.IsEmpty Then Exit For
                            Await Task.Delay(20)
                        Next
                        Verify(ModpackManager.ResourceDownloads.IsEmpty AndAlso Not File.Exists(Target), "game launch during download")
                    Finally
                        McLaunchLoader = Original
                    End Try
                    Mark("MCP game launch before resource commit")
                End If
                Dim Result = Await InvokeTool("pcl_install_resource", Params)
                If Pair.Key = "mod" Then
                    Await WaitJob(Result)
                    If Source = "CurseForge" Then
                        Verify(File.Exists(Instance.PathVersion & "mods/cfapi-1.jar"), "CF dependency")
                        Mark("MCP CF required Fabric API and optional dependency filtering")
                    End If
                End If
                For i = 1 To 250
                    If File.Exists(Target) AndAlso ModpackManager.ResourceDownloads.IsEmpty Then Exit For
                    Await Task.Delay(20)
                Next
                Verify(CInt(Result("taskId")) > 0 AndAlso File.ReadAllBytes(Target).SequenceEqual(File.ReadAllBytes(Home & CStr(Version("file")))), "installed " & Target)
                Await InvokeTool("pcl_install_resource", Params, True)
                Mark("MCP " & Source & " direct " & Pair.Key & " installation and no overwrite")
            Next
        Next
        File.WriteAllText(JsonPath, FabricJson.ToString().Replace("net.fabricmc:fabric-loader:", "org.quiltmc:quilt-loader:"))
        Await InvokeTool("pcl_export_modpack", New With {.instanceId = Id, .preset = "mods"}, True)
        File.WriteAllText(JsonPath, FabricJson.ToString())
        File.WriteAllText(Instance.PathVersion & "config/sample.toml", "show = true")
        File.WriteAllText(Instance.PathVersion & "config/remote.json", "{""pwd"":""example""}")
        Dim PackFolder = Instance.PathVersion & "resourcepacks/folder/"
        Directory.CreateDirectory(PackFolder & "assets/test")
        Directory.CreateDirectory(PackFolder & "assets/backup/textures")
        File.WriteAllText(PackFolder & "assets/backup/textures/test.png", "texture")
        Directory.CreateDirectory(PackFolder & "assets/marked")
        File.WriteAllText(PackFolder & "assets/marked/.pcl-world-backup", "")
        File.WriteAllText(PackFolder & "assets/marked/omit.json", "{}")
        Directory.CreateDirectory(PackFolder & "saves/world")
        File.WriteAllText(PackFolder & "pack.mcmeta", "{}")
        File.WriteAllText(PackFolder & "assets/test/item.json", "{}")
        File.WriteAllText(PackFolder & "saves/world/level.dat", "world")
        File.WriteAllText(PackFolder & "accounts.json", "{}")
        File.WriteAllText(Instance.PathVersion & "config/access.json", "{""token"":""private""}")
        Dim JsonConfig = Path.Combine(Instance.PathVersion, "config", "compat.jsonc")
        File.WriteAllText(JsonConfig, "// 数据包模式" & vbLf & "{""datapack_mode"":""UNITE""}")
        File.WriteAllText(Instance.PathVersion & "config/remote.jsonc", "{""password"":""example""}")
        Const MetaFile As String = "config/openloader/packs/machines/pack.mcmeta"
        Dim MetaSource = Path.Combine(Instance.PathVersion, MetaFile)
        Directory.CreateDirectory(Path.GetDirectoryName(MetaSource))
        File.WriteAllText(MetaSource, "{""pack"":{""description"":""machines"",""pack_format"":48}}")
        File.WriteAllText(Instance.PathVersion & "config/pack.mcmeta", "{}")
        File.WriteAllText(Instance.PathVersion & "config/openloader/packs/machines/note.mcmeta", "{}")
        Directory.CreateDirectory(Instance.PathVersion & "config/openloader/packs/other")
        File.WriteAllText(Instance.PathVersion & "config/openloader/packs/other/pack.mcmeta", "{""auth"":""example""}")
        Dim DataFiles As New List(Of String)
        Const ItemId As String = "{""item"":""example:gold_token""}"
        For Each RootName In {"datapacks", "global_data_packs"}
            Directory.CreateDirectory(Instance.PathVersion & RootName)
            File.Copy(Instance.PathVersion & "resourcepacks/demo.zip", Instance.PathVersion & RootName & "/secret_rooms_compat.zip")
            DataFiles.Add(RootName & "/secret_rooms_compat.zip")
            For Each Part In {"pack.mcmeta", "data/demo/recipe/coin.json", "data/demo/function/stats/track.mcfunction", "data/demo/function/cache/a.mcfunction", "data/demo/structure/castle.schem"}
                Dim Relative = RootName & "/unpacked/" & Part
                Dim FullPath = Path.Combine(Instance.PathVersion, Relative)
                Directory.CreateDirectory(Path.GetDirectoryName(FullPath))
                File.WriteAllText(FullPath, If(Part.EndsWith(".json"), ItemId, "{}"))
                DataFiles.Add(Relative)
            Next
        Next
        Dim ImportantFiles = {"icon.png", "resource_assorts.json", "kubejs_extra/server_scripts/main.js", "kubejs_extra/config/common.json", "scripts/start.zs",
                              "patchouli_books/book/book.json", "openloader/data/demo.zip", "global_packs/test/pack.mcmeta",
                              "structures/example.nbt", "global_resource_packs/test.zip", "optional_data_packs/sample.zip",
                              "moonlight-global-datapacks/recipes.zip", "template_one/data/demo.snbt", "packmenu/menu.png",
                              "template_one/datapacks/demo/data/example/advancements/story.json", "config/stats/layout.json",
                              "maps/demo/datapacks/demo/data/example/function/stats/track.mcfunction",
                              "maps/demo/datapacks/demo/data/example/advancements/story.json",
                              "template_one/datapacks/demo/data/example/function/stats/track.mcfunction",
                              "patchouli_books/book/coin.json", "scripts/coin.zs",
                              "config/openloader/packs/machines/data/demo/recipe/coin.json", "openloader/data/demo/recipe/coin.json",
                              "config/ftbquests/quests/data.snbt", "config/example-server.toml", "defaultconfigs/ftbessentials-server.snbt"}
        Dim NotShared = {"template_one/playerdata/example.nbt", "template_one/stats/example.json", "scripts/debug.cmd",
                         "kubejs_extra/config/web_server.json", "kubejs_extra/probe/example.json", "config/servers.json",
                         "datapacks/unpacked_extra/recipe.json", "global_data_packs/notes.txt", "datapacks/unpacked/notes.txt",
                         "maps/demo/stats/1234.json", "maps/demo/advancements/12345678-1234-1234-1234-123456789abc.json",
                         "template_one/advancements/12345678-1234-1234-1234-123456789abc.json", "template_credentials/example.png",
                         "kubejs_account/assets/example.png", "kubejs_session/info.json", "template_password/config.json",
                         "scripts/backup.zip", "template_one/backup.zip", "openloader/data/world-backup-2026.zip",
                         "config/jei/world/example.json", "config/essential/user.json", "config/backup/data.snbt"}
        For Each Relative In ImportantFiles.Concat(NotShared)
            Dim FullPath = Path.Combine(Instance.PathVersion, Relative)
            Directory.CreateDirectory(Path.GetDirectoryName(FullPath))
            File.WriteAllText(FullPath, If(Relative.EndsWith("/coin.json") OrElse Relative.EndsWith("/coin.zs"), ItemId, "{}"))
        Next
        Dim KubeRoot = Path.Combine(Instance.PathVersion, "kubejs")
        Dim KubeFiles = {"startup_scripts/registry.js", "client_scripts/server_sync.js", "server_scripts/模组/配方.js",
                         "server_scripts/tweaks/ids.json", "server_scripts/stats/recipe.js", "config/common.json", "package.json",
                         "data/test/recipe/add.json", "assets/test/lang/zh_cn.json", "assets/test/textures/item.png"}
        Dim Excluded = {"README.txt", "jsconfig.json", "probe/test.json", "exported/list.json", "saves/world/level.dat",
                        "server_scripts/jsconfig.json", "server_scripts/node_modules/library/main.js", "server_scripts/.hidden.js",
                        "server_scripts.bak/old.js", "server_scripts.old/old.js", "server_scripts/backup-2025/old.js",
                        "server_scripts/gold_token.ts", "data/test/secret.bin", "config/server.bak",
                        "server_scripts/backup/old.js", "server_scripts/debug.cmd", "config/accounts.json", "config/key.pem",
                        "config/auth.json", "config/user.json", "config/profiles/data.json", "config/history.toml",
                        "assets/logs/test.json", "data/test/tool.exe", "data/test/snapshot/.pcl-world-backup", "data/test/snapshot/note.json"}
        For Each Relative In KubeFiles.Concat(Excluded)
            Dim FullPath = Path.Combine(KubeRoot, Relative)
            Directory.CreateDirectory(Path.GetDirectoryName(FullPath))
            File.WriteAllText(FullPath, "测试 " & Relative)
        Next
        File.WriteAllText(Path.Combine(KubeRoot, "server_scripts/connect.js"), "const password = 'example'")
        File.WriteAllText(Path.Combine(KubeRoot, "config/remote.json"), "{""token"":""example""}")
        File.WriteAllText(Path.Combine(KubeRoot, "config/web_server.json"), "{""auth"":""example""}")
        File.WriteAllText(Path.Combine(KubeRoot, "server_scripts/connection.js"), "const auth = 'example'")
        For Each JsonName In {"server_scripts/tweaks/ids.json", "data/test/recipe/add.json"}
            File.WriteAllText(Path.Combine(KubeRoot, JsonName), "{""item"":""example:gold_token""}")
        Next
        File.WriteAllText(Path.Combine(KubeRoot, "data/test/recipe/service.json"), "{""token"":""example:gold_token""}")
        File.WriteAllText(Path.Combine(KubeRoot, "server_scripts/模组/配方.js"), "event.remove({output:'example:gold_token'})")
        File.WriteAllText(Path.Combine(KubeRoot, "server_scripts/large.js"), New String(" "c, 4 * 1024 * 1024 + 1))
        Dim LinkedVersion As New McVersion("1.21.1")
        Dim RejectedLink = False
        Try
            Dim LinkedRoot As New McpExport(Home & "kube-linked-root", LinkedVersion, "configured", CancellationToken.None)
        Catch ex As IOException
            RejectedLink = ex.Message.Contains("kubejs")
        End Try
        Verify(RejectedLink, "KubeJS root junction rejected")
        Dim LinkedChild As New McpExport(Home & "kube-linked-sub", LinkedVersion, "configured", CancellationToken.None)
        Verify(LinkedChild.Count = 0, "KubeJS child junction ignored")
        Dim KubeAttributes = File.GetAttributes(KubeRoot)
        Try
            File.SetAttributes(KubeRoot, KubeAttributes Or FileAttributes.Hidden)
            Dim WithHiddenRoot As New McpExport(Instance.PathVersion, New McVersion("1.21.1"), "configured", CancellationToken.None)
            Verify(Not WithHiddenRoot.Summary.Contains("kubejs ×"), "hidden KubeJS root")
        Finally
            File.SetAttributes(KubeRoot, KubeAttributes)
        End Try
        Dim PreviousInstance = PageInstanceLeft.Instance
        Try
            PageInstanceLeft.Instance = Instance
            Dim Manual As New PageInstanceExport()
            Dim RefreshOptions = GetType(PageInstanceExport).GetMethod("RefreshAllOptionsUI", Reflection.BindingFlags.NonPublic Or Reflection.BindingFlags.Instance)
            RefreshOptions.Invoke(Manual, Nothing)
            Verify(Manual.CheckOptionsImportantData.Checked AndAlso Manual.CheckOptionsModSettings.Checked AndAlso
                   DirectCast(Manual.CheckOptionsImportantData.Tag, ExportOption).Rules = ModpackExportRules.ImportantData AndAlso
                   DirectCast(Manual.CheckOptionsModSettings.Tag, ExportOption).Rules = ModpackExportRules.ModSettings, "manual default export options")
            Mark("WPF important pack data and Mod settings checked by default")
        Finally
            PageInstanceLeft.Instance = PreviousInstance
        End Try
        Dim priorQuestions = Questions
        For Each invalid In {"curseforge", "7z", ".zip", "../zip", ""}
            Dim rejected = Await Send("tools/call", JObject.FromObject(New With {.name = "pcl_export_modpack",
                .arguments = New With {.instanceId = Id, .preset = "resources", .format = invalid}}))
            Verify(CInt(rejected("error")("code")) = -32602 AndAlso Questions = priorQuestions, "invalid export format")
        Next
        For Each spec In {("mods", "mrpack"), ("resources", "mrpack"), ("configured", "mrpack"),
                          ("mods", "zip"), ("resources", "zip"), ("configured", "zip")}
            Dim preset = spec.Item1
            Dim extension = spec.Item2
            Dim ExportArgs = JObject.FromObject(New With {.instanceId = Id, .preset = preset, .packVersion = "2.1.0"})
            If preset = "configured" Then ExportArgs.Remove("preset")
            If preset = "resources" OrElse extension <> "mrpack" Then ExportArgs("format") = extension
            SaveTarget = Home & "download/" & preset & "-wrong." & If(extension = "zip", "mrpack", "zip")
            Allow = True
            ExportFilter = Nothing
            Await InvokeTool("pcl_export_modpack", ExportArgs, True)
            Verify(ExportFilter = extension AndAlso Not File.Exists(SaveTarget), "format mismatch")
            SaveTarget = Home & "download/" & preset & "." & extension
            Allow = False
            Await InvokeTool("pcl_export_modpack", ExportArgs, True)
            Verify(Not File.Exists(SaveTarget), "declined export")
            Allow = True
            Dim Exported = Await InvokeTool("pcl_export_modpack", ExportArgs)
            Dim completed = Await WaitJob(Exported)
            Verify(CStr(Exported("format")) = extension AndAlso CStr(completed("result")("format")) = extension AndAlso
                   CStr(completed("result")("artifactId")) = CStr(Exported("artifactId")) AndAlso
                   File.Exists(SaveTarget) AndAlso PageInstanceExport.ActiveExports.IsEmpty, "export completion")
            Using Archive = ZipFile.OpenRead(SaveTarget)
                Verify((Archive.GetEntry("overrides/config/compat.jsonc") IsNot Nothing) = (Preset = "configured") AndAlso
                       Archive.GetEntry("overrides/config/remote.jsonc") Is Nothing, "JSONC preset and privacy")
                Verify((Archive.GetEntry("overrides/" & MetaFile) IsNot Nothing) = (Preset = "configured") AndAlso
                       Archive.GetEntry("overrides/config/openloader/packs/other/pack.mcmeta") Is Nothing, "OpenLoader metadata and privacy")
                For Each Relative In DataFiles
                    Verify((Archive.GetEntry("overrides/" & Relative) IsNot Nothing) = (Preset <> "mods"), "unpacked data " & Relative)
                Next
                For Each Relative In ImportantFiles
                    Verify((Archive.GetEntry("overrides/" & Relative) IsNot Nothing) = (Preset = "configured"), "important data " & Relative)
                Next
                For Each Relative In NotShared
                    Verify(Archive.GetEntry("overrides/" & Relative) Is Nothing, "excluded data " & Relative)
                Next
                Verify(Archive.Entries.Select(Function(e) e.FullName).Distinct(StringComparer.OrdinalIgnoreCase).Count() =
                       Archive.Entries.Count, "no duplicate entries")
                '2 个敏感入口、5 项私密配置路径、4 项敏感文本、1 项超大脚本。固定排除的文件和目录不计入。
                Verify(CInt(Exported("skippedKubeJs")) = If(Preset = "configured", 12, 0) AndAlso
                    CInt(completed("result")("skippedKubeJs")) = CInt(Exported("skippedKubeJs")), "KubeJS filtering reported")
                Const KubePrefix As String = "overrides/kubejs/"
                Verify(Archive.Entries.Where(Function(e) e.FullName.StartsWith(KubePrefix)).Count() =
                       If(Preset = "configured", KubeFiles.Length, 0), "KubeJS scope, privacy and backup exclusion")
                If Preset = "configured" Then
                    For Each Relative In KubeFiles
                        Using Input = Archive.GetEntry(KubePrefix & Relative).Open(), Data As New MemoryStream()
                            Input.CopyTo(Data)
                            Verify(Data.ToArray().SequenceEqual(File.ReadAllBytes(Path.Combine(KubeRoot, Relative))), "KubeJS bytes " & Relative)
                        End Using
                    Next
                End If
                Verify(Archive.GetEntry("manifest.json") Is Nothing AndAlso Archive.GetEntry("modrinth.index.json") IsNot Nothing, "plain zip layout")
                Verify(Archive.Entries.Count = CInt(Exported("files")) + 1 AndAlso Archive.GetEntry("overrides/mods/support.jar") IsNot Nothing, "export count")
                Verify((Archive.GetEntry("overrides/resourcepacks/demo.zip") IsNot Nothing) = (Preset <> "mods"), "export preset")
                Verify((Archive.GetEntry("overrides/config/sample.toml") IsNot Nothing) = (Preset = "configured") AndAlso
                    Archive.GetEntry("overrides/config/access.json") Is Nothing AndAlso Archive.GetEntry("overrides/config/remote.json") Is Nothing, "config export")
                Verify((Archive.GetEntry("overrides/resourcepacks/folder/assets/test/item.json") IsNot Nothing) = (Preset <> "mods") AndAlso
                    (Archive.GetEntry("overrides/resourcepacks/folder/assets/backup/textures/test.png") IsNot Nothing) = (Preset <> "mods") AndAlso
                    Archive.GetEntry("overrides/resourcepacks/folder/assets/marked/omit.json") Is Nothing AndAlso
                    Archive.GetEntry("overrides/resourcepacks/folder/accounts.json") Is Nothing, "folder privacy")
                Verify(Not Archive.Entries.Any(Function(e) e.FullName.Contains("private") OrElse e.FullName.Contains("disabled") OrElse
                    e.FullName.Contains("PCL/") OrElse e.FullName.Contains("saves/")), "export exclusions")
                Using Reader As New StreamReader(Archive.GetEntry("modrinth.index.json").Open())
                    Dim Index = JObject.Parse(Reader.ReadToEnd())
                    Verify(CStr(Index("versionId")) = "2.1.0" AndAlso CStr(Index("dependencies")("fabric-loader")) = "0.4.8+build.155" AndAlso CStr(Index("dependencies")("minecraft")) = "1.21.1", "dependencies")
                End Using
            End Using
            Await InvokeTool("pcl_export_modpack", ExportArgs, True)
            Dim Mode = If(Preset = "mods", "verify", If(Preset = "resources", "install", "launch"))
            Dim TestArgs = New With {.artifactId = CStr(Exported("artifactId")), .mode = Mode}
            Dim Report = Await WaitJob(Await InvokeTool("pcl_test_modpack", TestArgs))
            Verify(CInt(Report("result")("issues")) > 0 AndAlso Not CBool(Report("result")("passed")), "trial issues")
            If Mode <> "verify" Then
                Verify(CBool(Report("result")("installed")), "trial install")
                Verify(Report("result")("examples").Any(Function(item) CStr(item("file")) = "light.zip"), "invalid archive reported")
            End If
            If Mode = "launch" Then
                LocalPack = SaveTarget
                Dim KubeInstance = "kube-roundtrip-" & extension
                Await WaitJob(Await InvokeTool("pcl_install_modpack", New With {.instanceName = KubeInstance, .platform = "local"}))
                Dim InstallRoot = Path.Combine(Home, "game/versions", KubeInstance)
                Verify(File.ReadAllBytes(Path.Combine(InstallRoot, "config/compat.jsonc")).SequenceEqual(
                       File.ReadAllBytes(JsonConfig)), "installed JSONC")
                Verify(File.ReadAllBytes(Path.Combine(InstallRoot, MetaFile)).SequenceEqual(
                       File.ReadAllBytes(MetaSource)), "installed OpenLoader pack metadata")
                For Each Relative In ImportantFiles.Concat(DataFiles)
                    Verify(File.ReadAllBytes(Path.Combine(InstallRoot, Relative)).SequenceEqual(
                           File.ReadAllBytes(Path.Combine(Instance.PathVersion, Relative))), "installed pack data " & Relative)
                Next
                Dim Restored = Path.Combine(InstallRoot, "kubejs")
                For Each Relative In KubeFiles
                    Verify(File.ReadAllBytes(Path.Combine(KubeRoot, Relative)).SequenceEqual(
                           File.ReadAllBytes(Path.Combine(Restored, Relative))), "installed KubeJS " & Relative)
                Next
                Mark("MCP configured KubeJS " & extension & " export, trial extraction, local install and byte comparison")
                Verify(CStr(Report("result")("launch")) = "window_ready", "trial launch")
                For Each Extra In {"menu", "world"}
                    Dim Test = New With {.artifactId = CStr(Exported("artifactId")), .mode = Extra}
                    Allow = False
                    Await InvokeTool("pcl_test_modpack", Test, True)
                    Allow = True
                    Dim Progress = Await WaitJob(Await InvokeTool("pcl_test_modpack", Test))
                    Dim Outcome = Progress("result")
                    Verify(CStr(Outcome("menu")) = "reached" AndAlso Not CBool(Outcome("passed")), "menu and dependency issues " & Outcome.ToString())
                    Verify(CStr(Outcome("world")) = If(Extra = "world", "entered", "not_requested") AndAlso
                        CBool(Outcome("worldCreated")) = (Extra = "world"), "trial " & Extra)
                    Verify(Not Directory.Exists(LastTrialFolder), "clean trial world")
                    Mark("MCP " & Extra & " confirmation, evidence, retained dependency findings and isolated cleanup")
                Next
            End If
        Next
        Mark("MCP artifact verification, temporary game installation, simulated launch, dependency diagnostics")
        Await CheckChanges(Instance, Id)
        Mark("MCP mrpack and zip formats, default, all presets, index, privacy, rejection and no overwrite")
    End Function

    Private Async Function CheckPackInstall() As Task
        Dim Root = Home & "game/versions/"
        Dim Online = New With {.instanceName = "direct-mr", .platform = "Modrinth", .projectId = "direct", .versionId = "direct1"}
        Dim Ambiguous = JObject.FromObject(Online)
        Ambiguous("versionId") = "ambiguous"
        Await InvokeTool("pcl_install_modpack", Ambiguous, True)
        Dim Installed = Await WaitJob(Await InvokeTool("pcl_install_modpack", Online))
        Verify(CInt(Installed("download")("finished")) > 0 AndAlso CInt(Installed("installation")("completed")) > 0 AndAlso
               Not Installed("installation").ToString().Contains(Home), "MCP install progress")
        Dim Folder = Root & Online.instanceName & "/"
        Dim Info = ModpackInfo.Load(Folder)
        Verify(Info.Source.Release = "direct1" AndAlso Info.LoaderVersion = "0.16.10" AndAlso CBool(Installed("result")("tracked")), "source")
        Verify(File.Exists(Folder & "config/direct.toml") AndAlso File.Exists(Folder & "resourcepacks/mr-resourcepack.zip") AndAlso
            Not File.Exists(Folder & "shaderpacks/mr-shader.zip") AndAlso Not File.Exists(Folder & ".pclignore"), "optional")
        Await InvokeTool("pcl_install_modpack", Online, True)
        Dim WithOptional = JObject.FromObject(Online)
        WithOptional("instanceName") = "optional-mr"
        WithOptional("includeOptional") = True
        Await WaitJob(Await InvokeTool("pcl_install_modpack", WithOptional))
        Verify(File.Exists(Root & "optional-mr/shaderpacks/mr-shader.zip"), "include optional")
        Await WaitJob(Await InvokeTool("pcl_install_modpack", New With {.instanceName = "direct-cf", .platform = "CurseForge",
            .projectId = "940", .versionId = "94000"}))
        Verify(ModpackInfo.Load(Root & "direct-cf").Source.Project = "940" AndAlso File.Exists(Root & "direct-cf/mods/cf-mod.jar"), "online CF pack")
        LocalPack = Home & "safe.zip"
        Await WaitJob(Await InvokeTool("pcl_install_modpack", New With {.instanceName = "local-cf", .platform = "local"}))
        Verify(ModpackInfo.Load(Root & "local-cf").Source Is Nothing AndAlso File.Exists(Root & "local-cf/config/local.txt"), "local source")
        LocalPack = Home & "unsafe.zip"
        Dim Bad = Await WaitJob(Await InvokeTool("pcl_install_modpack", New With {.instanceName = "unsafe", .platform = "local"}), "failed")
        Verify(Not Directory.Exists(Root & "unsafe") AndAlso Not Directory.EnumerateDirectories(Home & "game", ".pcl-install-*").Any() AndAlso
            CStr(Bad("error")("code")) = "UNSUPPORTED_PACK_FILE", "protected setup " & Bad.ToString())
        Mark("MCP direct MR, CF and local CF pack install, exact components, optional selection, provenance, protected paths and duplicate refusal")
    End Function

    Friend Async Function Run(Instance As McInstance) As Task
        McInstanceList(McInstanceCardType.API) = New List(Of McInstance) From {Instance}
        McInstanceList(McInstanceCardType.Hidden) = New List(Of McInstance) From {New McInstance(Home & "game\versions\private")}
        McInstanceListLoader.State = LoadState.Finished
        DlClientListMojangLoader.Output = New DlClientListResult With {.Value = JObject.FromObject(
            New With {.versions = {New With {.id = "1.21.1", .type = "release", .url = "https://example.invalid/"},
                New With {.id = "1.12.2", .type = "release", .url = "https://example.invalid/"}}})}
        FrmMain = New FormMain()
        Verify(FrmMain.Title.Trim() = "PCL Aurora" AndAlso DirectCast(FrmMain.PanTitleAurora.Child, TextBlock).Text = "AURORA", "Aurora title")
        Dim Link = GetType(ModSecret).GetMethod("GetReleaseDownloadUrl", Reflection.BindingFlags.Static Or Reflection.BindingFlags.NonPublic)
        For Each V In {"2.99.6.0", "2.100.0.0"}
            Dim Brand = If(V = "2.99.6.0", "Reborn", "Aurora")
            Verify(CStr(Link.Invoke(Nothing, {"v" & V})) = $"https://github.com/merlin-kitsune/pcl-aurora/releases/download/v{V}/PCL2-{Brand}-{V}.zip", "release link")
        Next
        Dim Product = FileVersionInfo.GetVersionInfo(Reflection.Assembly.GetExecutingAssembly().Location).ProductName
        Verify(Product = "PCL Aurora" AndAlso IsPclLauncherProduct(Product) AndAlso IsPclLauncherProduct("Plain Craft Launcher") AndAlso
            Not IsPclLauncherProduct("Plain Craft Launcher Admin Manager"), "embedded launcher product")
        Mark("Aurora WPF subtitle, pack launcher detection and old/new release asset links")
        FrmMain.PageCurrent = FormMain.PageType.Setup
        Dim SettingsPage As New PageSetupSystem()
        FrmSetupLeft = New PageSetupLeft()
        FrmSetupSystem = SettingsPage
        FrmMain.PageLeft = FrmSetupLeft
        FrmMain.PageRight = SettingsPage
        FrmMain.PanMainLeft.Child = FrmSetupLeft
        FrmMain.PanMainRight.Child = New MyPageRight With {.PageState = MyPageRight.PageStates.ContentStay}
        Dim Canvas = FrmMain.PanMain
        FrmMain.PanForm.Children.Remove(Canvas)
        FrmMain.PanForm.Children.Remove(FrmMain.PanMsg)
        Grid.SetColumnSpan(FrmMain.PanMsg, 2)
        Canvas.Children.Add(FrmMain.PanMsg)
        Canvas.Width = 830
        Canvas.Height = 432
        Canvas.Background = New SolidColorBrush(Color.FromRgb(242, 247, 253))
        FrmMain.PanMainLeft.Background = Brushes.White
        Dim Param As New HwndSourceParameters("MCP test") With {
            .WindowStyle = &H80000000, .ExtendedWindowStyle = &H08000000, .Width = 1660, .Height = 864}
        Using Host As New HwndSource(Param)
            Host.RootVisual = Canvas
            ModAnimation.AniStart()
            FrmSetupLeft.TriggerShowAnimation()
            FrmSetupLeft.ItemSystem.SetChecked(True, True, False)
            Await Task.Delay(830)
            SettingsPage.PanBack.ScrollToVerticalOffset(SettingsPage.CardMcp.TranslatePoint(New Point(), SettingsPage.PanMain).Y - 5)
            Verify(SettingsPage.CheckMcp.IsLoaded, $"load setup {SettingsPage.IsLoaded} {Canvas.IsLoaded} {FrmMain.PageRight.GetType.Name} {FrmSetupLeft.PageID}")
            Verify(Not SettingsPage.CheckMcp.Checked AndAlso Not SettingsPage.BtnMcpJson.IsEnabled, "default off")
            SettingsPage.CheckMcp.SetChecked(True, True)
            Verify(ModMcp.Server.Running, "start " & ModMcp.Server.Status)
            Await Task.Delay(580)
            Canvas.UpdateLayout()
            Dim Bitmap As New System.Windows.Media.Imaging.RenderTargetBitmap(830, 432, 96, 96, PixelFormats.Pbgra32)
            Bitmap.Render(Canvas)
            Dim Encoder As New System.Windows.Media.Imaging.PngBitmapEncoder()
            Encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(Bitmap))
            Using Sink = File.Create(Home & "mcp.png")
                Encoder.Save(Sink)
            End Using
            Await Exercise(Instance, SettingsPage)
        End Using
    End Function
End Module
