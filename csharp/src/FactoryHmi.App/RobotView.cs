using System.Windows;
using System.Windows.Media;
using FactoryHmi.Operations;

namespace FactoryHmi.App;

/// <summary>
/// 설비 카드에 그리는 작은 로봇 그림. 모양과 위치 계산은 Operations의 RobotGeometry(순수 함수, 시험 있음)가 하고
/// 이 클래스는 그 결과를 선과 원으로 그리고, 서버 값이 0.5초마다 와도 팔이 부드럽게 움직이게 한다.
/// </summary>
public sealed class RobotView : FrameworkElement
{
    public static readonly DependencyProperty Joint1Property = Register(nameof(Joint1), typeof(double), 90.0);
    public static readonly DependencyProperty Joint2Property = Register(nameof(Joint2), typeof(double), 20.0);
    public static readonly DependencyProperty GripperClosedProperty = Register(nameof(GripperClosed), typeof(bool), false);
    public static readonly DependencyProperty ShapeProperty = Register(nameof(Shape), typeof(RobotShape), RobotShape.Articulated);
    public static readonly DependencyProperty BodyProperty = Register(nameof(Body), typeof(Brush), Brushes.Orange);

    private static readonly Brush ColumnBrush = Freeze("#556073");
    private static readonly Brush BaseBrush = Freeze("#39414F");
    private static readonly Brush JointBrush = Freeze("#161B22");
    private static readonly Brush JointRing = Freeze("#8B949E");
    private static readonly Brush SteelBrush = Freeze("#B0BAC8");
    private static readonly Brush AxisBrush = Freeze("#8B949E");
    private static readonly Brush ConveyorBrush = Freeze("#3B4350");
    private static readonly Brush ConveyorEdge = Freeze("#566079");
    private static readonly Brush PalletBrush = Freeze("#7A6A48");
    private static readonly Brush ShadowBrush = Freeze("#33000000");

    private double _joint1 = 90, _joint2 = 20;            // 지금 그리고 있는 각도 (목표를 향해 움직인다)
    private bool _initialized;
    private TimeSpan _lastFrame;

    public RobotView()
    {
        Loaded += (_, _) => CompositionTarget.Rendering += OnFrame;
        Unloaded += (_, _) => CompositionTarget.Rendering -= OnFrame;
        IsHitTestVisible = false;
    }

    /// <summary>관절 1(어깨 회전, 도). 서버 값 90이 정면이다.</summary>
    public double Joint1 { get => (double)GetValue(Joint1Property); set => SetValue(Joint1Property, value); }

    /// <summary>관절 2(팔꿈치 숙임, 도).</summary>
    public double Joint2 { get => (double)GetValue(Joint2Property); set => SetValue(Joint2Property, value); }

    public bool GripperClosed { get => (bool)GetValue(GripperClosedProperty); set => SetValue(GripperClosedProperty, value); }
    public RobotShape Shape { get => (RobotShape)GetValue(ShapeProperty); set => SetValue(ShapeProperty, value); }

    /// <summary>팔의 몸통 색. 설비 상태에 따라 바뀐다(주황 정상, 노랑 주의, 빨강 이상, 회색 끊김).</summary>
    public Brush Body { get => (Brush)GetValue(BodyProperty); set => SetValue(BodyProperty, value); }

    private static DependencyProperty Register(string name, Type type, object defaultValue) =>
        DependencyProperty.Register(name, type, typeof(RobotView),
            new FrameworkPropertyMetadata(defaultValue, FrameworkPropertyMetadataOptions.AffectsRender, OnChanged));

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (RobotView)d;
        // 처음 값이 들어올 때는 부드럽게 따라가지 않고 바로 맞춘다 (화면을 열자마자 팔이 한참 움직이지 않게)
        if (!view._initialized && (e.Property == Joint1Property || e.Property == Joint2Property))
        {
            view._joint1 = view.Joint1;
            view._joint2 = view.Joint2;
            view._initialized = true;
        }
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        double dt = _lastFrame == default ? 0 : (now - _lastFrame).TotalSeconds;
        _lastFrame = now;
        if (dt <= 0 || dt > 0.5) return;                    // 처음 프레임이나 오래 멈췄다 돌아온 프레임은 건너뛴다
        double n1 = Smoothing.Towards(_joint1, Joint1, dt);
        double n2 = Smoothing.Towards(_joint2, Joint2, dt);
        if (Math.Abs(n1 - _joint1) > 0.005 || Math.Abs(n2 - _joint2) > 0.005)
        {
            _joint1 = n1;
            _joint2 = n2;
            InvalidateVisual();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 10 || h < 10) return;
        var f = RobotGeometry.Frame;
        double scale = Math.Min(w / (f.MaxX - f.MinX), h / (f.MaxY - f.MinY));
        double offX = (w - scale * (f.MaxX - f.MinX)) / 2 - f.MinX * scale;
        double offY = (h - scale * (f.MaxY - f.MinY)) / 2 + f.MaxY * scale;
        Point P(Point2 p) => new(offX + p.X * scale, offY - p.Y * scale);       // 세계(위쪽이 +y) → 화면(아래쪽이 +y)

        var drawing = RobotGeometry.Build(Shape, _joint1, _joint2, GripperClosed);
        var floor = P(RobotGeometry.Project(0, 0, 0.0));
        dc.DrawEllipse(ShadowBrush, null, floor, 1.2 * scale, 0.28 * scale);      // 바닥의 옅은 그림자

        foreach (var part in drawing.Parts.OrderBy(p => p.Role))                  // 정렬은 안정적이라 같은 종류는 만든 순서 그대로
        {
            double width = Math.Max(1.5, part.Width * scale);
            if (part.Role == PartRole.Joint)
            {
                dc.DrawEllipse(JointBrush, new Pen(JointRing, Math.Max(1, width * 0.12)), P(part.A), width / 2, width / 2);
                continue;
            }
            var pen = new Pen(BrushFor(part.Role), width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            dc.DrawLine(pen, P(part.A), P(part.B));
            if (part.Role == PartRole.Conveyor)                                   // 컨베이어 위쪽 가장자리 선
                dc.DrawLine(new Pen(ConveyorEdge, 1), new Point(P(part.A).X, P(part.A).Y - width / 2), new Point(P(part.B).X, P(part.B).Y - width / 2));
        }
    }

    private Brush BrushFor(PartRole role) => role switch
    {
        PartRole.Conveyor => ConveyorBrush,
        PartRole.Pallet => PalletBrush,
        PartRole.Base => BaseBrush,
        PartRole.Column => ColumnBrush,
        PartRole.Link => Body,
        PartRole.Axis => AxisBrush,
        _ => SteelBrush,                                                          // 손과 손가락
    };

    private static Brush Freeze(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }
}
