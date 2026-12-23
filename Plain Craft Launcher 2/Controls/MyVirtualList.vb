''' <summary>
''' 在页面原有的滚动容器中按需显示定高行。总高度与数据量同步，行控件只覆盖视口及两侧的缓冲区。
''' </summary>
Public Class MyVirtualList
    Inherits Grid

    Private Viewer As ScrollViewer
    Private RowHeight As Double
    Private FirstIndex As Integer = -1
    Private EndIndex As Integer = -1
    Private ReadOnly Rows As New Dictionary(Of Integer, FrameworkElement)
    Private Bind As Func(Of Integer, FrameworkElement, FrameworkElement)
    Public Property ItemCount As Integer
        Get
            Return _ItemCount
        End Get
        Private Set(value As Integer)
            _ItemCount = value
        End Set
    End Property
    Private _ItemCount As Integer

    Public Sub SetRows(Count As Integer, ItemHeight As Double, BindRow As Func(Of Integer, FrameworkElement, FrameworkElement))
        ItemCount = Count
        RowHeight = ItemHeight
        Height = Count * RowHeight
        Bind = BindRow
        FirstIndex = -1
        UpdateViewport(Me, EventArgs.Empty)
    End Sub

    Private Sub OnListLoaded() Handles Me.Loaded
        Dim ParentElement As DependencyObject = Me
        Do
            ParentElement = VisualTreeHelper.GetParent(ParentElement)
        Loop Until ParentElement Is Nothing OrElse TypeOf ParentElement Is ScrollViewer
        Viewer = TryCast(ParentElement, ScrollViewer)
        '卡片展开和收起会改变列表起点，即使滚动条未移动也要检查。
        AddHandler LayoutUpdated, AddressOf UpdateViewport
        UpdateViewport(Me, EventArgs.Empty)
    End Sub

    Private Sub OnListUnloaded() Handles Me.Unloaded
        RemoveHandler LayoutUpdated, AddressOf UpdateViewport
        Viewer = Nothing
        UpdateViewport(Me, EventArgs.Empty)
    End Sub

    Private Sub UpdateViewport(Sender As Object, e As EventArgs)
        Dim First = 0, Limit = 0
        '加载动画暂时隐藏整页时保留这一屏，显示后再绑定新数据。
        If ItemCount > 0 AndAlso Viewer IsNot Nothing AndAlso Not IsVisible Then Return
        If ItemCount > 0 AndAlso Viewer IsNot Nothing AndAlso Viewer.IsAncestorOf(Me) Then
            Dim Offset = -TranslatePoint(New Point(), Viewer).Y
            First = Math.Max(0, CInt(Math.Floor(Offset / RowHeight)) - 2)
            Limit = Math.Min(ItemCount, CInt(Math.Ceiling((Offset + Viewer.ViewportHeight) / RowHeight)) + 2)
            If First >= Limit Then First = 0 : Limit = 0
        End If
        If First = FirstIndex AndAlso Limit = EndIndex Then Return
        Dim Rebind = FirstIndex = -1
        FirstIndex = First
        EndIndex = Limit
        Using UiDiagnostics.Track("刷新可见行", ItemCount)
            RenderRows(First, Limit, Rebind)
        End Using
    End Sub

    Private Sub RenderRows(First As Integer, Limit As Integer, Rebind As Boolean)
        For Each Index In Rows.Keys.ToArray()
            If Index >= First AndAlso Index < Limit Then Continue For
            Children.Remove(Rows(Index))
            Rows.Remove(Index)
        Next
        For Index = First To Limit - 1
            Dim OldRow As FrameworkElement = Nothing
            If Rows.TryGetValue(Index, OldRow) AndAlso Not Rebind Then Continue For
            Dim Row = Bind(Index, OldRow)
            If Row Is OldRow Then Continue For
            If OldRow IsNot Nothing Then Children.Remove(OldRow)
            Row.VerticalAlignment = VerticalAlignment.Top
            Row.Margin = New Thickness(0, Index * RowHeight, 0, 0)
            Rows(Index) = Row
            Children.Add(Row)
        Next
    End Sub
End Class
