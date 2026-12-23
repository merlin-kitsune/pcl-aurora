Public Class MyImage
    Inherits Image

#Region "公开属性"

    ''' <summary>
    ''' 网络图片的缓存有效期。
    ''' 在这个时间后，才会重新尝试下载图片。
    ''' </summary>
    Public FileCacheExpiredTime As New TimeSpan(7, 0, 0, 0) '7 天

    ''' <summary>
    ''' 是否允许将网络图片存储到本地用作缓存。
    ''' </summary>
    Public Property EnableCache As Boolean
        Get
            Return GetValue(EnableCacheProperty)
        End Get
        Set(value As Boolean)
            SetValue(EnableCacheProperty, value)
        End Set
    End Property
    Public Shared Shadows ReadOnly EnableCacheProperty As DependencyProperty = DependencyProperty.Register(
        "EnableCache", GetType(Boolean), GetType(MyImage), New PropertyMetadata(True))

    ''' <summary>
    ''' 与 Image 的 Source 类似。
    ''' 若输入以 http 开头的字符串，则会尝试下载图片然后显示；若 EnableCache 设为 True，图片还会保存为本地缓存。
    ''' 支持 WebP 格式的图片。
    ''' </summary>
    Public Shadows Property Source As String '覆写 Image 的 Source 属性
        Get
            Return _Source
        End Get
        Set(value As String)
            If value = "" Then value = Nothing
            If _Source = value Then Return
            _Source = value
            If Not IsInitialized Then Return '属性读取顺序修正：在完成 XAML 属性读取后再触发图片加载（#4868）
            Load()
        End Set
    End Property
    Private _Source As String = ""
    Public Shared Shadows ReadOnly SourceProperty As DependencyProperty = DependencyProperty.Register(
        "Source", GetType(String), GetType(MyImage), New PropertyMetadata(New PropertyChangedCallback(
    Sub(sender, e) If sender IsNot Nothing Then CType(sender, MyImage).Source = e.NewValue.ToString())))

    ''' <summary>
    ''' 若 Source 是一个网络图片，该地址将作为第二图片源。
    ''' </summary>
    Public Property FallbackSource As String
        Get
            Return _FallbackSource
        End Get
        Set(value As String)
            _FallbackSource = value
        End Set
    End Property
    Private _FallbackSource As String = Nothing

    ''' <summary>
    ''' 正在下载网络图片时显示的本地图片。
    ''' </summary>
    Public Property LoadingSource As String
        Get
            Return _LoadingSource
        End Get
        Set(value As String)
            _LoadingSource = value
        End Set
    End Property
    Private _LoadingSource As String = "pack://application:,,,/images/Icons/NoIcon.png"

#End Region

    ''' <summary>
    ''' 实际被呈现的图片地址。
    ''' </summary>
    Public Property ActualSource As String
        Get
            Return _ActualSource
        End Get
        Set(value As String)
            If value = "" Then value = Nothing
            If _ActualSource = value Then Return
            _ActualSource = value
            Try
                Dim Bitmap As ImageSource = If(value Is Nothing, Nothing, New MyBitmap(value)) '在这里先触发可能的文件读取，尽量避免在 UI 线程中读取文件
                RunInUi(Sub() MyBase.Source = Bitmap)
            Catch ex As Exception
                Logger.Warn(ex, $"加载图片失败（{value}）")
                Try
                    If value.StartsWithF(PathTemp, True) Then FileUtils.Delete(value)
                Catch
                End Try
            End Try
        End Set
    End Property
    Private _ActualSource As String = Nothing

    '安装流程可提前保存此路径，等文件下载完成后再检查，避免取到加载中的占位图。
    Friend ReadOnly Property FileSource As String
        Get
            If EnableCache AndAlso Source IsNot Nothing AndAlso Source.StartsWithF("http") Then Return CachePath(Source)
            Return ActualSource
        End Get
    End Property
    Private Shared Function CachePath(Url As String) As String
        Return $"{PathTemp}MyImage\{Url.GetStableHashCode()}.png"
    End Function

    '本地包只在可见时解码预览。远程图标及其镜像都不可用时使用该预览。
    Private PackPreview As Lazy(Of ImageSource)
    Friend Sub SetPackIcon(Url As String, Preview As Lazy(Of ImageSource))
        If Not IsWebUrl(Url) Then Url = Nothing
        If PackPreview Is Preview AndAlso _Source = Url AndAlso ActualSource IsNot Nothing Then Return
        PackPreview = Preview
        FallbackSource = If(Url Is Nothing, Nothing, DlSourceModGet(Url))
        _Source = Url
        Load()
    End Sub
    Private Shared Function IsWebUrl(Value As String) As Boolean
        Dim Address As Uri = Nothing
        Return Uri.TryCreate(Value, UriKind.Absolute, Address) AndAlso (Address.Scheme = Uri.UriSchemeHttps OrElse Address.Scheme = Uri.UriSchemeHttp)
    End Function
    Friend Sub ClearIcon()
        PackPreview = Nothing
        RequestId += 1
        _Source = Nothing
        ActualSource = Nothing
    End Sub
    Private Async Function LoadPreview(Request As Integer, Preview As Lazy(Of ImageSource)) As Task
        ActualSource = LoadingSource
        If Preview Is Nothing Then Return
        Dim Local = Await Task.Run(Function() Preview.Value)
        If Request <> RequestId OrElse Local Is Nothing Then Return
        _ActualSource = "pack.png"
        MyBase.Source = Local
    End Function

    Private RequestId As Integer
    Private Async Sub Load() _
        Handles Me.Initialized '属性读取顺序修正：在完成 XAML 属性读取后再触发图片加载（#4868）
        RequestId += 1
        Dim Request = RequestId
        '空
        If Source Is Nothing Then
            If PackPreview Is Nothing Then
                ActualSource = Nothing
            Else
                Await LoadPreview(Request, PackPreview)
            End If
            Return
        End If
        '本地图片
        If Not Source.StartsWithF("http") Then
            ActualSource = Source
            Return
        End If
        '在 UI 上快照请求。磁盘重试和图片解码都不能占用 Dispatcher。
        Dim Url = Source, Fallback = FallbackSource
        Dim Cached = EnableCache, Expiry = FileCacheExpiredTime
        Dim TempPath = CachePath(Url) & If(Cached, "", GetUuid())
        ActualSource = LoadingSource
        If Cached Then
            Try
                Dim Hit = Await Task.Run(
                Function()
                    Dim Info = FileUtils.GetInfo(TempPath)
                    If Not Info.Exists Then Return (Bitmap:=DirectCast(Nothing, ImageSource), Fresh:=False)
                    Return (Bitmap:=DecodeFile(TempPath), Fresh:=Date.Now - Info.LastWriteTime < Expiry)
                End Function)
                If Request <> RequestId Then Return
                If Hit.Bitmap IsNot Nothing Then
                    _ActualSource = TempPath
                    MyBase.Source = Hit.Bitmap
                    If Hit.Fresh Then Return
                End If
            Catch ex As Exception
                If Request <> RequestId Then Return
                Logger.Warn(ex, "读取缓存图片失败，将重新下载")
            End Try
        End If

        Try
            Dim Bitmap = Await DownloadImage(Url, Fallback, TempPath, Cached, PackPreview IsNot Nothing)
            If Request <> RequestId Then Return
            _ActualSource = TempPath
            MyBase.Source = Bitmap
        Catch ex As Exception
            If Request <> RequestId Then Return
            If PackPreview IsNot Nothing Then
                Logger.Warn(ex, "下载资源图标失败，将使用本地预览", LogBehavior.None)
            ElseIf Not String.IsNullOrEmpty(Fallback) AndAlso Not Fallback.StartsWithF("http") Then
                ActualSource = Fallback
                Logger.Warn(ex, $"下载图片失败，使用本地备用图片（{Url}）")
            Else
                Logger.Warn(ex, $"下载图片失败（{Url}，备用：{Fallback}）", LogBehavior.None)
            End If
            If PackPreview Is Nothing Then Return
        End Try
        If Request = RequestId AndAlso PackPreview IsNot Nothing AndAlso ActualSource = LoadingSource Then Await LoadPreview(Request, PackPreview)
    End Sub

    '同一张图标滚出再滚回视口时，共用一个下载器和冻结后的图片。非缓存请求使用独立临时路径。
    Private Shared ReadOnly Downloads As New ConcurrentDictionary(Of String, Task(Of ImageSource))
    Private Shared Function DownloadImage(Url As String, Fallback As String, TempPath As String, Cached As Boolean, IsPack As Boolean) As Task(Of ImageSource)
        Dim Pending As New TaskCompletionSource(Of ImageSource)(TaskCreationOptions.RunContinuationsAsynchronously)
        Dim Current = Downloads.GetOrAdd(TempPath, Pending.Task)
        If Current IsNot Pending.Task Then Return Current
        Try
            RunInNewThread(
            Sub()
                Try
                    Dim Bitmap As ImageSource
                    Dim HasMirror = IsWebUrl(Fallback) AndAlso Url <> Fallback
                    If IsPack AndAlso HasMirror Then
                        '源站返回成功也可能是错误页，能解码才算成功。
                        Try
                            NetDownloadByLoader(Url, TempPath, SimulateBrowserHeaders:=True)
                            Bitmap = DecodeFile(TempPath)
                        Catch ex As Exception
                            Logger.Warn(ex, "读取资源图标失败，将尝试镜像", LogBehavior.None)
                            FileUtils.Delete(TempPath)
                            NetDownloadByLoader(Fallback, TempPath, SimulateBrowserHeaders:=True)
                            Bitmap = DecodeFile(TempPath)
                        End Try
                    Else
                        NetDownloadByLoader(If(HasMirror, {Url, Fallback}, {Url}), TempPath, SimulateBrowserHeaders:=True)
                        Bitmap = DecodeFile(TempPath)
                    End If
                    If Not Cached Then FileUtils.Delete(TempPath)
                    Pending.TrySetResult(Bitmap)
                Catch ex As Exception
                    Try
                        FileUtils.Delete(TempPath)
                    Catch
                    End Try
                    Pending.TrySetException(ex)
                Finally
                    Downloads.TryRemove(TempPath, Nothing)
                End Try
            End Sub, "MyImage PicLoader " & GetUuid() & "#", ThreadPriority.BelowNormal)
        Catch ex As Exception
            Downloads.TryRemove(TempPath, Nothing)
            Pending.TrySetException(ex)
        End Try
        Return Current
    End Function

    '没有整合包在线来源时，只使用已经落盘的项目图片。
    Friend Shared Function CachedIcon(Url As String) As ImageSource
        If Not IsWebUrl(Url) Then Return Nothing
        Try
            Dim Local = CachePath(Url)
            If File.Exists(Local) Then Return DecodeFile(Local)
        Catch ex As Exception
            Logger.Warn(ex, "读取本地项目图标失败", LogBehavior.None)
        End Try
        Return Nothing
    End Function

    Private Shared Function DecodeFile(Path As String) As ImageSource
        Using UiDiagnostics.Track("读取网络图片缓存")
            Dim Bitmap As New MyBitmap(Path)
            Using Bitmap.Pic
                'MyBitmap 转换时复制像素并 Freeze，可安全地跨线程交给 WPF。
                Return CType(Bitmap, ImageSource)
            End Using
        End Using
    End Function

End Class