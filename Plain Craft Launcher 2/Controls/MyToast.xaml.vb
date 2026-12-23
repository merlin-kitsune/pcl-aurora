Imports System.Windows.Media.Animation

Public Class MyToast
    Friend ReadOnly Property Context As String
        Get
            Return TitleText.Text
        End Get
    End Property
    Friend ReadOnly Property ToastType As HintType
    Private DragStart As Double?
    Private Closing As Boolean

    Friend Sub New(Message As String, Kind As HintType)
        InitializeComponent()
        ToastType = Kind
        TitleText.Text = Message
        TitleText.ToolTip = Message
        Const Circle = "M10,1 A9,9 0 1 1 9.99,1 Z "
        Dim Accent As Color
        Select Case Kind
            Case HintType.Green
                Accent = Color.FromRgb(30, 166, 102)
                Symbol.Data = Geometry.Parse(Circle & "M6,10 L9,13 14,7")
            Case HintType.Red
                Accent = Color.FromRgb(232, 73, 68)
                Symbol.Data = Geometry.Parse(Circle & "M6,10 H14")
            Case HintType.Warning
                Accent = Color.FromRgb(222, 147, 19)
                Symbol.Data = Geometry.Parse("M10,1.5 L19,18 1,18 Z M10,7 V11 M10,14 V14.2")
            Case Else
                Accent = Color.FromRgb(42, 143, 230)
                Symbol.Data = Geometry.Parse(Circle & "M10,9 V14 M10,5.8 V6")
        End Select
        Symbol.Stroke = New SolidColorBrush(Accent)
        Progress.Fill = Symbol.Stroke
    End Sub

    Private Shared Function Motion(Start As Double, Finish As Double, Ms As Double) As DoubleAnimation
        Return New DoubleAnimation(Start, Finish, TimeSpan.FromMilliseconds(Ms * AniSpeed)) With {.EasingFunction = New QuadraticEase()}
    End Function

    Friend Sub Show(Optional Repeat As Boolean = False)
        If DragStart.HasValue Then Return
        Closing = False
        IsHitTestVisible = True
        Slide.BeginAnimation(TranslateTransform.XProperty, Motion(If(Repeat, -9, 40), 0, 180))
        BeginAnimation(OpacityProperty, Motion(If(Repeat, 0.75, 0), 1, 140))
        Dim Ms = (800 + Context.Length.Clamp(5, 23) * 180) * AniSpeed
        Dim Countdown As New DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(Ms))
        AddHandler Countdown.Completed, Sub() Dismiss()
        Remaining.ScaleX = 1
        Remaining.BeginAnimation(ScaleTransform.ScaleXProperty, Countdown)
    End Sub

    Friend Sub Dismiss(Optional Immediate As Boolean = False)
        If Immediate Then
            Detach()
            Return
        End If
        If Closing Then Return
        Closing = True
        DragStart = Nothing
        If IsMouseCaptured Then ReleaseMouseCapture()
        IsHitTestVisible = False
        Remaining.ScaleX = Remaining.ScaleX
        Remaining.BeginAnimation(ScaleTransform.ScaleXProperty, Nothing)
        Dim Fade = Motion(Opacity, 0, 140)
        AddHandler Fade.Completed, Sub()
                                       If Closing Then Detach()
                                   End Sub
        Slide.BeginAnimation(TranslateTransform.XProperty, Motion(Slide.X, Slide.X + If(Slide.X < 0, -35, 35), 140))
        BeginAnimation(OpacityProperty, Fade)
    End Sub

    Private Sub Detach()
        DragStart = Nothing
        If IsMouseCaptured Then ReleaseMouseCapture()
        Remaining.BeginAnimation(ScaleTransform.ScaleXProperty, Nothing)
        TryCast(Parent, Panel)?.Children.Remove(Me)
    End Sub

    Private Sub CloseClick() Handles BtnClose.Click
        Dismiss()
    End Sub

    Private Sub StartDrag(sender As Object, e As MouseButtonEventArgs) Handles Me.MouseLeftButtonDown
        If BtnClose.IsMouseOver OrElse Closing OrElse Not CaptureMouse() Then Return
        DragStart = e.GetPosition(DirectCast(Parent, IInputElement)).X
        Slide.X = Slide.X
        Opacity = Opacity
        Remaining.ScaleX = Remaining.ScaleX
        Slide.BeginAnimation(TranslateTransform.XProperty, Nothing)
        BeginAnimation(OpacityProperty, Nothing)
        Remaining.BeginAnimation(ScaleTransform.ScaleXProperty, Nothing)
        e.Handled = True
    End Sub

    Private Sub MoveDrag(sender As Object, e As MouseEventArgs) Handles Me.MouseMove
        If Not DragStart.HasValue Then Return
        Slide.X = e.GetPosition(DirectCast(Parent, IInputElement)).X - DragStart.Value
        Opacity = Math.Max(0.35, 1 - Math.Abs(Slide.X) / Math.Max(1, ActualWidth))
    End Sub

    Private Sub EndDrag() Handles Me.MouseLeftButtonUp, Me.LostMouseCapture
        If Not DragStart.HasValue Then Return
        DragStart = Nothing
        If IsMouseCaptured Then ReleaseMouseCapture()
        If Math.Abs(Slide.X) >= Math.Max(24, ActualWidth * 0.12) Then
            Dismiss()
        Else
            Slide.X = 0
            Opacity = 1
            Show(Repeat:=True)
        End If
    End Sub
End Class
