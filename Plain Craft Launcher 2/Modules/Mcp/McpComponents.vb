Imports System.Text.RegularExpressions

Namespace Mcp
    '与安装页共用列表和安装条目。Agent 只能提交清单中精确匹配的版本号。
    Friend Module McpComponents
        Friend Class Choice
            Friend Version As String
            Friend Forge As DlForgeVersionEntry
            Friend NeoForge As DlNeoForgeListEntry
            Friend LiteLoader As DlLiteLoaderListEntry
        End Class

        Friend Function Catalog(Args As JObject, Token As CancellationToken) As IEnumerable(Of Choice)
            Dim Game = CStr(Args("gameVersion"))
            If RestrictMcDownload OrElse Not GameVersions().Any(Function(v) CStr(v("id")) = Game) Then
                Throw New McpToolException("请先在游戏下载页加载可用的 Minecraft 版本。")
            End If
            Dim Versions As New List(Of Choice)
            Select Case CStr(Args("loader"))
                Case "Fabric"
                    DlFabricListLoader.WaitForExit(c:=Token)
                    Dim Manifest = DlFabricListLoader.Output.Value
                    If Manifest("game").Any(Function(v) CStr(v("version")) = Game) Then
                        For Each Item In Manifest("loader")
                            Versions.Add(New Choice With {.Version = CStr(Item("version"))})
                        Next
                    End If
                Case "Forge"
                    If Not McVersion.IsStandardFormat(Game) Then Return Versions
                    Dim Worker As New LoaderTask(Of String, List(Of DlForgeVersionEntry))("DlForgeVersion " & Game, AddressOf DlForgeVersionMain)
                    Try
                        Worker.WaitForExit(Game, c:=Token)
                    Catch ex As Exception When Worker.Error?.Message = "无"
                        Return Versions
                    Finally
                        If Token.IsCancellationRequested Then Worker.Cancel()
                    End Try
                    For Each Item In Worker.Output
                        If Item.Inherit = Game AndAlso Item.Category <> "universal" AndAlso Item.Category <> "client" Then
                            Versions.Add(New Choice With {.Version = Item.VersionName, .Forge = Item})
                        End If
                    Next
                Case "NeoForge"
                    DlNeoForgeListLoader.WaitForExit(c:=Token)
                    For Each Item In DlNeoForgeListLoader.Output.Value
                        If Item.Inherit = Game Then Versions.Add(New Choice With {.Version = Item.VersionName, .NeoForge = Item})
                    Next
                Case "LiteLoader"
                    DlLiteLoaderListLoader.WaitForExit(c:=Token)
                    For Each Item In DlLiteLoaderListLoader.Output.Value
                        If Item.Inherit = Game Then Versions.Add(New Choice With {.Version = CStr(Item.JsonToken("version")), .LiteLoader = Item})
                    Next
            End Select
            Return Versions.Where(Function(v) Regex.IsMatch(If(v.Version, ""), "\A[A-Za-z0-9][A-Za-z0-9._+-]{0,79}\z")).
                GroupBy(Function(v) v.Version, StringComparer.Ordinal).Select(Function(g) g.First())
        End Function
    End Module
End Namespace
