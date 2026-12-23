Imports Microsoft.Win32
Imports Newtonsoft.Json.Linq

''' <summary>
''' 把旧版 Reborn 的 PCLDebug 注册表迁移到与原版 PCL 共用的 PCL 注册表。
''' 迁移遵循“PCL 优先”：目标已有值不覆盖，账号只做并集，缓存只在 PCL 不完整时整组补全。
''' </summary>
Friend Module ModSettingsMigration

    Private Const LegacyIdentify As String = "0000-0000-0000-0000"
    Private Const CurrentUserPrefix As String = "HKEY_CURRENT_USER\"

    Private ReadOnly CacheNames As String() = {
        "CacheMsV2OAuthRefresh",
        "CacheMsV2Access",
        "CacheMsV2ProfileJson",
        "CacheMsV2Uuid",
        "CacheMsV2Name",
        "CacheMsV2Expires"
    }

    Private Enum CacheState
        NotComplete
        Complete
        Imported
        Failed
    End Enum

    Private Class PendingWrite
        Public Name As String
        Public Encrypted As Boolean
        Public Expected As String
        Public Sub New(Name As String, Encrypted As Boolean, Expected As String)
            Me.Name = Name
            Me.Encrypted = Encrypted
            Me.Expected = Expected
        End Sub
    End Class

    ''' <summary>
    ''' 执行一次迁移。源键不存在时直接返回 True；任何一步失败都返回 False 且不删除源键。
    ''' </summary>
    Friend Function Migrate(sourcePath As String, destPath As String, identify As String) As Boolean
        Try
            If String.IsNullOrWhiteSpace(identify) Then
                Logger.Warn("迁移旧版 Reborn 设置失败：识别码为空")
                Return False
            End If
            Dim sourceSubKey As String = GetSubKeyPath(sourcePath)
            Dim destSubKey As String = GetSubKeyPath(destPath)
            If sourceSubKey Is Nothing OrElse destSubKey Is Nothing Then
                Logger.Warn("迁移旧版 Reborn 设置失败：注册表路径无效")
                Return False
            End If

            Using sourceKey As RegistryKey = Registry.CurrentUser.OpenSubKey(sourceSubKey, False)
                If sourceKey Is Nothing Then Return True

                Dim names As String() = sourceKey.GetValueNames()
                Dim pending As New List(Of PendingWrite)()
                Dim settingsCopied As Integer = 0
                Dim unknownCopied As Integer = 0
                Dim accountsAdded As Integer = 0

                '已知的注册表设置按“目标缺失才补”迁移。
                For Each name As String In names
                    If IsSpecialName(name) OrElse IsCacheName(name) OrElse name = "LoginMsJson" Then Continue For
                    If Not Settings.Entries.ContainsKey(name) Then Continue For
                    Dim entry As Settings.Setting = Settings.Entries(name)
                    If entry.Source <> Settings.Sources.Registry Then Continue For
                    If RegistryUtils.Has(destPath, name) Then Continue For
                    Dim raw As String = ReadStringValue(sourceKey, name)
                    If raw Is Nothing Then Continue For
                    Dim expected As String = Nothing
                    Dim valueToWrite As String
                    If entry.Encrypted Then
                        If Not TryDecrypt(raw, LegacyIdentify, expected) Then
                            Logger.Warn($"迁移旧版 Reborn 设置失败：无法解密 {name}")
                            Return False
                        End If
                        valueToWrite = Settings.DesEncrypt(expected, "PCL" & identify)
                    Else
                        expected = raw
                        valueToWrite = raw
                    End If
                    RegistryUtils.Write(destPath, name, valueToWrite)
                    pending.Add(New PendingWrite(name, entry.Encrypted, expected))
                    settingsCopied += 1
                Next

                '微软账号并集：目标账号优先，只补源中不存在的用户名。
                If Array.IndexOf(names, "LoginMsJson") >= 0 Then
                    Dim added As Integer = 0
                    If Not MigrateLoginAccounts(sourceKey, destPath, identify, added) Then Return False
                    accountsAdded = added
                End If

                '当前账号缓存：PCL 完整则保留，PCL 不完整且旧缓存完整则整组补全。
                Dim cacheState As CacheState = MigrateCache(sourceKey, destPath, identify)
                If cacheState = CacheState.Failed Then Return False

                '未知值只在目标缺失时复制；CustomEvent* 保持原样。
                For Each name As String In names
                    If IsSpecialName(name) OrElse IsCacheName(name) OrElse name = "LoginMsJson" Then Continue For
                    If Settings.Entries.ContainsKey(name) Then Continue For
                    If RegistryUtils.Has(destPath, name) Then Continue For
                    Dim raw As String = ReadStringValue(sourceKey, name)
                    If raw Is Nothing Then Continue For
                    '未知值没有可靠的类型信息，按原字符串复制；不再尝试解密，避免把明文误判成密文。
                    Dim valueToWrite As String = raw
                    Dim encrypted As Boolean = False
                    Dim expected As String = raw
                    RegistryUtils.Write(destPath, name, valueToWrite)
                    pending.Add(New PendingWrite(name, encrypted, expected))
                    unknownCopied += 1
                Next

                '逐项回读校验；任何一项不一致都不删除源键。
                For Each item As PendingWrite In pending
                    If Not VerifyWrite(destPath, identify, item) Then
                        Logger.Warn($"迁移旧版 Reborn 设置后回读校验失败：{item.Name}")
                        Return False
                    End If
                Next

                '缓存标记必须在缓存判定之后写入，避免 FormMain 的老 CacheMs* 迁移覆盖完整缓存。
                If cacheState = CacheState.Complete OrElse cacheState = CacheState.Imported Then
                    If Not EnsureCacheMigrated(destPath) Then
                        Logger.Warn("迁移旧版 Reborn 设置后无法写入 CacheMsV2Migrated")
                        Return False
                    End If
                End If

                '源键中存在非字符串值时不能删除源键，否则这些值会静默丢失。
                For Each name As String In names
                    If sourceKey.GetValueKind(name) <> RegistryValueKind.String Then
                        Logger.Warn("旧版 Reborn 注册表包含非字符串值，已保留源键以便人工处理")
                        Return True
                    End If
                Next
                '删除前先关闭源键句柄，否则 Windows 可能拒绝删除仍打开的键。
                sourceKey.Dispose()
                DeleteSourceKey(sourcePath)
                Logger.Info($"已迁移旧版 Reborn 设置：设置 {settingsCopied} 项，账号 {accountsAdded} 个，未知值 {unknownCopied} 项，缓存状态 {cacheState}")
                Return True
            End Using
        Catch ex As Exception
            Logger.Warn(ex, "迁移旧版 Reborn 设置失败，保留 PCLDebug 以便下次启动重试")
            Return False
        End Try
    End Function

    Private Function MigrateLoginAccounts(sourceKey As RegistryKey, destPath As String, identify As String, ByRef added As Integer) As Boolean
        added = 0
        If sourceKey.GetValueKind("LoginMsJson") <> RegistryValueKind.String Then
            Logger.Warn("迁移旧版 Reborn 设置失败：LoginMsJson 不是字符串")
            Return False
        End If
        Dim sourceRaw As String = ReadStringValue(sourceKey, "LoginMsJson")
        If sourceRaw Is Nothing Then Return True
        Dim sourcePlain As String = Nothing
        If Not TryDecrypt(sourceRaw, LegacyIdentify, sourcePlain) Then
            Logger.Warn("迁移旧版 Reborn 设置失败：无法解密 LoginMsJson")
            Return False
        End If
        Dim sourceJson As JObject
        Try
            sourceJson = JObject.Parse(sourcePlain)
        Catch ex As Exception
            Logger.Warn(ex, "迁移旧版 Reborn 设置失败：LoginMsJson 不是有效的 JSON")
            Return False
        End Try
        If sourceJson.Count = 0 Then Return True

        Dim destJson As New JObject()
        Dim destRawObject As Object = RegistryUtils.TryRead(destPath, "LoginMsJson", Nothing)
        If destRawObject IsNot Nothing Then
            Dim destRaw As String = TryCast(destRawObject, String)
            If String.IsNullOrEmpty(destRaw) Then
                Logger.Warn("迁移旧版 Reborn 设置失败：目标 LoginMsJson 不是字符串")
                Return False
            End If
            Dim destPlain As String = Nothing
            If Not TryDecrypt(destRaw, identify, destPlain) Then
                Logger.Warn("迁移旧版 Reborn 设置失败：无法解密目标 LoginMsJson")
                Return False
            End If
            Try
                destJson = JObject.Parse(destPlain)
            Catch ex As Exception
                Logger.Warn(ex, "迁移旧版 Reborn 设置失败：目标 LoginMsJson 不是有效的 JSON")
                Return False
            End Try
        End If

        For Each pair As KeyValuePair(Of String, JToken) In sourceJson
            If pair.Value.Type <> JTokenType.String Then Continue For
            If destJson.Property(pair.Key) IsNot Nothing Then Continue For
            destJson(pair.Key) = pair.Value.DeepClone()
            added += 1
        Next
        If added = 0 Then Return True

        Dim mergedText As String = destJson.ToString(Newtonsoft.Json.Formatting.None)
        RegistryUtils.Write(destPath, "LoginMsJson", Settings.DesEncrypt(mergedText, "PCL" & identify))
        Return VerifyLoginJson(destPath, identify, destJson)
    End Function

    Private Function VerifyLoginJson(destPath As String, identify As String, expected As JObject) As Boolean
        Dim rawObject As Object = RegistryUtils.TryRead(destPath, "LoginMsJson", Nothing)
        Dim raw As String = TryCast(rawObject, String)
        If raw Is Nothing Then Return False
        Dim plain As String = Nothing
        If Not TryDecrypt(raw, identify, plain) Then Return False
        Dim actual As JObject
        Try
            actual = JObject.Parse(plain)
        Catch
            Return False
        End Try
        If actual.Count <> expected.Count Then Return False
        For Each pair As KeyValuePair(Of String, JToken) In expected
            Dim token As JToken = actual(pair.Key)
            If token Is Nothing OrElse Not JToken.DeepEquals(token, pair.Value) Then Return False
        Next
        Return True
    End Function

    Private Function MigrateCache(sourceKey As RegistryKey, destPath As String, identify As String) As CacheState
        Dim sourceValues As New Dictionary(Of String, String)()
        For Each name As String In CacheNames
            Dim raw As String = ReadStringValue(sourceKey, name)
            If raw Is Nothing Then Continue For
            Dim plain As String = Nothing
            If Not TryDecrypt(raw, LegacyIdentify, plain) Then
                Logger.Warn($"迁移旧版 Reborn 设置失败：无法解密缓存 {name}")
                Return CacheState.Failed
            End If
            sourceValues(name) = plain
        Next
        Dim sourceComplete As Boolean = IsCompleteCache(sourceValues)

        Dim destValues As New Dictionary(Of String, String)()
        For Each name As String In CacheNames
            Dim rawObject As Object = RegistryUtils.TryRead(destPath, name, Nothing)
            If rawObject Is Nothing Then Continue For
            Dim raw As String = TryCast(rawObject, String)
            If String.IsNullOrEmpty(raw) Then Continue For
            Dim plain As String = Nothing
            If Not TryDecrypt(raw, identify, plain) Then
                Logger.Warn($"迁移旧版 Reborn 设置失败：无法解密目标缓存 {name}")
                Return CacheState.Failed
            End If
            destValues(name) = plain
        Next
        Dim destComplete As Boolean = IsCompleteCache(destValues)

        If destComplete Then Return CacheState.Complete
        If Not sourceComplete Then Return CacheState.NotComplete

        For Each name As String In CacheNames
            RegistryUtils.Write(destPath, name, Settings.DesEncrypt(sourceValues(name), "PCL" & identify))
        Next
        For Each name As String In CacheNames
            Dim rawObject As Object = RegistryUtils.TryRead(destPath, name, Nothing)
            Dim raw As String = TryCast(rawObject, String)
            Dim plain As String = Nothing
            If raw Is Nothing OrElse Not TryDecrypt(raw, identify, plain) OrElse plain <> sourceValues(name) Then
                Logger.Warn($"迁移旧版 Reborn 缓存后回读校验失败：{name}")
                Return CacheState.Failed
            End If
        Next
        Return CacheState.Imported
    End Function

    Private Function IsCompleteCache(values As Dictionary(Of String, String)) As Boolean
        For Each name As String In {"CacheMsV2OAuthRefresh", "CacheMsV2Access", "CacheMsV2ProfileJson", "CacheMsV2Uuid", "CacheMsV2Name"}
            Dim value As String = Nothing
            If Not values.TryGetValue(name, value) OrElse String.IsNullOrEmpty(value) Then Return False
        Next
        Dim expiresText As String = Nothing
        If Not values.TryGetValue("CacheMsV2Expires", expiresText) OrElse String.IsNullOrEmpty(expiresText) Then Return False
        Dim expires As Long
        Return Long.TryParse(expiresText, expires) AndAlso expires > 0
    End Function

    Private Function EnsureCacheMigrated(destPath As String) As Boolean
        Dim current As Object = RegistryUtils.TryRead(destPath, "CacheMsV2Migrated", Nothing)
        If current IsNot Nothing AndAlso String.Equals(Convert.ToString(current), "True", StringComparison.OrdinalIgnoreCase) Then Return True
        RegistryUtils.Write(destPath, "CacheMsV2Migrated", "True")
        Dim saved As Object = RegistryUtils.TryRead(destPath, "CacheMsV2Migrated", Nothing)
        Return saved IsNot Nothing AndAlso String.Equals(Convert.ToString(saved), "True", StringComparison.OrdinalIgnoreCase)
    End Function

    Private Function VerifyWrite(destPath As String, identify As String, item As PendingWrite) As Boolean
        Dim rawObject As Object = RegistryUtils.TryRead(destPath, item.Name, Nothing)
        Dim raw As String = TryCast(rawObject, String)
        If raw Is Nothing Then Return False
        If Not item.Encrypted Then Return raw = item.Expected
        Dim plain As String = Nothing
        Return TryDecrypt(raw, identify, plain) AndAlso plain = item.Expected
    End Function

    Private Function TryDecrypt(cipher As String, identify As String, ByRef plain As String) As Boolean
        plain = Nothing
        If String.IsNullOrEmpty(cipher) Then Return False
        Try
            plain = Settings.DesDecrypt(cipher, "PCL" & identify)
            Return True
        Catch
            Return False
        End Try
    End Function

    Private Function ReadStringValue(sourceKey As RegistryKey, name As String) As String
        Dim value As Object = sourceKey.GetValue(name, Nothing, RegistryValueOptions.DoNotExpandEnvironmentNames)
        If value Is Nothing Then Return Nothing
        If sourceKey.GetValueKind(name) <> RegistryValueKind.String Then
            Logger.Warn($"迁移旧版 Reborn 设置时跳过非字符串值：{name}")
            Return Nothing
        End If
        Dim text As String = TryCast(value, String)
        If text = RegistryUtils.NULL_STRING Then Return Nothing
        Return text
    End Function

    Private Function IsSpecialName(name As String) As Boolean
        Return name = "Identify" OrElse name = "LoginMsImportedFromPCL" OrElse name = "CacheMsV2Migrated" OrElse
               name = "SystemLastVersionReg" OrElse name = "SystemHighestSavedBetaVersionReg" OrElse
               name = "SystemHighestBetaVersionReg" OrElse name = "SystemHighestAlphaVersionReg" OrElse
               name = "SystemLastVersionReborn" OrElse name = "SystemHighestSavedBetaVersionReborn" OrElse
               name = "SystemHighestBetaVersionReborn" OrElse name = "SystemHighestAlphaVersionReborn"
    End Function

    Private Function IsCacheName(name As String) As Boolean
        Return Array.IndexOf(CacheNames, name) >= 0
    End Function

    Private Function GetSubKeyPath(fullPath As String) As String
        If String.IsNullOrWhiteSpace(fullPath) Then Return Nothing
        If Not fullPath.StartsWith(CurrentUserPrefix, StringComparison.OrdinalIgnoreCase) Then Return Nothing
        Return fullPath.Substring(CurrentUserPrefix.Length)
    End Function

    Private Sub DeleteSourceKey(sourcePath As String)
        Dim subKey As String = GetSubKeyPath(sourcePath)
        If subKey Is Nothing Then Return
        Try
            Registry.CurrentUser.DeleteSubKeyTree(subKey, False)
        Catch ex As Exception
            Logger.Warn(ex, "删除旧版 Reborn 注册表失败，保留源键以便下次启动重试")
            Return
        End Try
        Using key As RegistryKey = Registry.CurrentUser.OpenSubKey(subKey, False)
            If key IsNot Nothing Then
                Logger.Warn("删除旧版 Reborn 注册表后仍存在，保留源键以便下次启动重试")
            End If
        End Using
    End Sub

End Module
