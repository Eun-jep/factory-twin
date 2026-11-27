using FactoryHmi.Operations;

namespace FactoryHmi.Modbus.Tests;

/// <summary>카드에 그리는 로봇 그림의 계산: 웹 3D와 같은 규칙인지, 칸 밖으로 안 나가는지.</summary>
public sealed class RobotGeometryTests
{
    private const double Tol = 1e-6;
    private static double Cos(double deg) => Math.Cos(deg * RobotGeometry.Deg);
    private static double Sin(double deg) => Math.Sin(deg * RobotGeometry.Deg);

    private static void Near(double expected, double actual, string what, double tol = Tol)
    {
        if (Math.Abs(expected - actual) > tol)
            throw new AssertionFailedException($"{what}: 기대 {expected:F6}, 실제 {actual:F6}");
    }

    /// <summary>화면 좌표에서 세계 좌표를 거꾸로 푼다 (시험에서 세계 위치로 확인하기 위해).</summary>
    private static (double X, double Z, double Y) Unproject(Point2 p, double knownZ)
    {
        // Project: sx = x + K*away*cos(35), sy = y + K*away*sin(35), away = -z
        double away = -knownZ;
        double sx = p.X - 0.5 * away * Cos(35);
        double sy = p.Y - 0.5 * away * Sin(35);
        return (sx, knownZ, sy);
    }

    // ---- 모양 규칙 -------------------------------------------------------------------------------
    [Test]
    public void Shape_follows_the_last_digits_of_the_name_like_the_web_view()
    {
        Check.Equal(RobotShape.Articulated, RobotGeometry.ShapeForName("ARM-01"));
        Check.Equal(RobotShape.Scara, RobotGeometry.ShapeForName("ARM-02"));
        Check.Equal(RobotShape.Articulated, RobotGeometry.ShapeForName("ARM-03"));
        Check.Equal(RobotShape.Scara, RobotGeometry.ShapeForName("ARM-10"));
        Check.Equal(RobotShape.Articulated, RobotGeometry.ShapeForName("ARM-11"));
        Check.Equal(RobotShape.Scara, RobotGeometry.ShapeForName("ARM-12  "));       // 끝의 공백은 무시
        Check.Equal(RobotShape.Articulated, RobotGeometry.ShapeForName("로봇"));       // 번호가 없으면 관절 팔
        Check.Equal(RobotShape.Articulated, RobotGeometry.ShapeForName(""));
        Check.Equal(RobotShape.Scara, RobotGeometry.ShapeForName("A1B2"));            // 맨 끝 번호만 본다
    }

    [Test]
    public void Slot_exposes_the_values_the_picture_needs()
    {
        using var _ = new TempDir();
        var slot = new EquipmentSlot("ARM-02", new FactoryHmi.Modbus.ModbusTcpClient("127.0.0.1", 1));
        Check.Equal(RobotShape.Scara, slot.Shape);
        Check.Equal(90.0, slot.Joint1Degrees);                 // 값을 받기 전에는 대기 자세
        Check.Equal(20.0, slot.Joint2Degrees);
        Check.False(slot.GripperClosed);
    }

    // ---- 관절 팔 -----------------------------------------------------------------------------------
    [Test]
    public void Articulated_tip_is_where_the_web_arm_would_be()
    {
        // 대기(90,20): 정면(yaw 0), 팔이 수평 거리 2.4*cos(20)
        var home = RobotGeometry.Build(RobotShape.Articulated, 90, 20, false);
        var (hx, hz, hy) = Unproject(home.Tip, 0);
        Near(2.4 * Cos(20), hx, "대기 x");
        Near(2.4 - 2.4 * Sin(20), hy, "대기 높이");

        // 집기(130,60): +40도는 컨베이어(뒤, -z) 쪽
        var pick = RobotGeometry.Build(RobotShape.Articulated, 130, 60, false);
        double reach = 2.4 * Cos(60);
        double z = -reach * Sin(40);
        var (px, _, py) = Unproject(pick.Tip, z);
        Near(reach * Cos(40), px, "집기 x");
        Near(2.4 - 2.4 * Sin(60), py, "집기 높이");
        Check.True(z < 0, "집기는 뒤쪽(컨베이어)이다");

        // 놓기(50,70): -40도는 팔레트(앞, +z) 쪽
        var place = RobotGeometry.Build(RobotShape.Articulated, 50, 70, false);
        double zPlace = -2.4 * Cos(70) * Sin(-40);
        Check.True(zPlace > 0, "놓기는 앞쪽(팔레트)이다");
        var (qx, _, qy) = Unproject(place.Tip, zPlace);
        Near(2.4 * Cos(70) * Cos(-40), qx, "놓기 x");
        Near(2.4 - 2.4 * Sin(70), qy, "놓기 높이");
    }

    [Test]
    public void More_elbow_bend_lowers_the_hand_and_shortens_the_reach()
    {
        var a = RobotGeometry.Build(RobotShape.Articulated, 90, 20, false).Tip;
        var b = RobotGeometry.Build(RobotShape.Articulated, 90, 70, false).Tip;
        Check.True(b.Y < a.Y, "팔꿈치를 더 숙이면 손이 낮아진다");
        Check.True(b.X < a.X, "수평으로 닿는 거리는 줄어든다");
    }

    [Test]
    public void Shoulder_swing_moves_the_hand_back_toward_the_conveyor_or_forward_toward_the_pallet()
    {
        var front = RobotGeometry.Build(RobotShape.Articulated, 90, 30, false).Tip;
        var toConveyor = RobotGeometry.Build(RobotShape.Articulated, 130, 30, false).Tip;   // 뒤로 = 화면에서 오른쪽 위
        var toPallet = RobotGeometry.Build(RobotShape.Articulated, 50, 30, false).Tip;      // 앞으로 = 화면에서 왼쪽 아래
        Check.True(toConveyor.Y > front.Y, "컨베이어(뒤) 쪽은 화면에서 더 위로 보인다");
        Check.True(toPallet.Y < front.Y, "팔레트(앞) 쪽은 화면에서 더 아래로 보인다");
    }

    // ---- 스카라 팔 -----------------------------------------------------------------------------------
    [Test]
    public void Scara_reaches_the_same_spot_as_the_articulated_arm_when_it_can()
    {
        // 집기·놓기 자세는 스카라가 닿을 수 있는 거리라서 같은 수평 위치에 닿아야 한다 (그래야 같은 컨베이어·팔레트를 집고 놓는다)
        foreach (var (j1, j2) in new[] { (130.0, 60.0), (50.0, 70.0) })
        {
            double yaw = (j1 - 90) * RobotGeometry.Deg;
            var (s1, e1, _) = RobotGeometry.ScaraPose(yaw, -j2 * RobotGeometry.Deg);
            double x = RobotGeometry.ScaraL1 * Math.Cos(s1) + RobotGeometry.ScaraL2 * Math.Cos(s1 + e1);
            double z = -(RobotGeometry.ScaraL1 * Math.Sin(s1) + RobotGeometry.ScaraL2 * Math.Sin(s1 + e1));
            double reach = 2.4 * Cos(j2);
            Near(reach * Math.Cos(yaw), x, $"스카라 x ({j1},{j2})");
            Near(-reach * Math.Sin(yaw), z, $"스카라 z ({j1},{j2})");
        }
    }

    [Test]
    public void Scara_home_is_clamped_to_what_the_two_links_can_reach()
    {
        // 대기 자세는 관절 팔(2.26)이 스카라가 닿는 최대(2.15)보다 멀다: 팔을 완전히 펴서 최대한 닿는다
        var (s, e, _) = RobotGeometry.ScaraPose(0, -20 * RobotGeometry.Deg);
        Near(0, e, "팔꿈치는 펴져 있다", 1e-3);
        double reach = RobotGeometry.ScaraL1 * Math.Cos(s) + RobotGeometry.ScaraL2 * Math.Cos(s + e);
        Near(RobotGeometry.ScaraL1 + RobotGeometry.ScaraL2, reach, "최대 거리", 1e-3);
    }

    [Test]
    public void Scara_links_keep_their_lengths_in_the_drawing_plane()
    {
        // 마디 길이는 그림에서도 (투영 전 세계 좌표로 보면) 변하지 않는다: 같은 높이의 두 점 사이 세계 거리
        foreach (var (j1, j2) in new[] { (90.0, 20.0), (130.0, 60.0), (50.0, 70.0), (110.0, 40.0) })
        {
            double yaw = (j1 - 90) * RobotGeometry.Deg;
            var (s1, e1, _) = RobotGeometry.ScaraPose(yaw, -j2 * RobotGeometry.Deg);
            double x1 = RobotGeometry.ScaraL1 * Math.Cos(s1), z1 = -RobotGeometry.ScaraL1 * Math.Sin(s1);
            double x2 = x1 + RobotGeometry.ScaraL2 * Math.Cos(s1 + e1), z2 = z1 - RobotGeometry.ScaraL2 * Math.Sin(s1 + e1);
            Near(RobotGeometry.ScaraL1, Math.Sqrt(x1 * x1 + z1 * z1), "첫째 마디");
            Near(RobotGeometry.ScaraL2, Math.Sqrt((x2 - x1) * (x2 - x1) + (z2 - z1) * (z2 - z1)), $"둘째 마디 ({j1},{j2})");
        }
    }

    [Test]
    public void Scara_hand_goes_down_only_while_picking_and_placing()
    {
        Near(0, RobotGeometry.ScaraPose(0, -20 * RobotGeometry.Deg).Drop, "대기에서는 안 내려감");
        Near(0.4, RobotGeometry.ScaraPose(0, -65 * RobotGeometry.Deg).Drop, "65도 이상이면 최대 깊이");
        Near(0.4, RobotGeometry.ScaraPose(0, -90 * RobotGeometry.Deg).Drop, "더 숙여도 최대 깊이를 넘지 않는다");
        Near(0.2, RobotGeometry.ScaraPose(0, -42.5 * RobotGeometry.Deg).Drop, "중간은 비례", 1e-6);

        var up = RobotGeometry.Build(RobotShape.Scara, 90, 20, false).Tip;
        var down = RobotGeometry.Build(RobotShape.Scara, 90, 65, false).Tip;
        Check.True(down.Y < up.Y - 0.3, "집을 때 집게가 눈에 띄게 내려간다");
    }

    // ---- 집게 -----------------------------------------------------------------------------------------
    [Test]
    public void Closed_gripper_has_fingers_closer_together_than_open()
    {
        foreach (var shape in new[] { RobotShape.Articulated, RobotShape.Scara })
        {
            double Gap(bool closed)
            {
                var fingers = RobotGeometry.Build(shape, 100, 40, closed).Parts.Where(p => p.Role == PartRole.Finger).ToList();
                Check.Equal(2, fingers.Count);
                double dx = fingers[0].A.X - fingers[1].A.X, dy = fingers[0].A.Y - fingers[1].A.Y;
                return Math.Sqrt(dx * dx + dy * dy);
            }
            Check.True(Gap(true) < Gap(false), $"{shape}: 쥐면 손가락 사이가 좁아진다");
        }
    }

    // ---- 칸 안에 들어가는가 ------------------------------------------------------------------------------
    [Test]
    public void Drawing_always_fits_the_fixed_frame_even_for_wild_values()
    {
        var f = RobotGeometry.Frame;
        var joint1 = new[] { 0.0, 50, 90, 130, 180, 6553.5, -100, double.NaN, double.PositiveInfinity };
        var joint2 = new[] { 0.0, 20, 70, 90, 6553.5, -50, double.NaN, double.NegativeInfinity };
        foreach (var shape in new[] { RobotShape.Articulated, RobotShape.Scara })
            foreach (var j1 in joint1)
                foreach (var j2 in joint2)
                    foreach (bool closed in new[] { false, true })
                    {
                        var d = RobotGeometry.Build(shape, j1, j2, closed);
                        foreach (var p in d.Parts)
                            foreach (var pt in new[] { p.A, p.B })
                            {
                                Check.True(double.IsFinite(pt.X) && double.IsFinite(pt.Y), $"유한하지 않은 좌표 {shape} {j1} {j2}");
                                Check.True(pt.X >= f.MinX && pt.X <= f.MaxX && pt.Y >= f.MinY && pt.Y <= f.MaxY,
                                    $"{shape} j1={j1} j2={j2} 부품 {p.Role} ({pt.X:F2},{pt.Y:F2})가 칸 밖");
                            }
                    }
    }

    [Test]
    public void Out_of_range_values_are_clamped_not_drawn_wildly()
    {
        var a = RobotGeometry.Build(RobotShape.Articulated, 6553.5, 20, false).Tip;       // 어깨는 +90도까지만
        var b = RobotGeometry.Build(RobotShape.Articulated, 180, 20, false).Tip;
        Near(b.X, a.X, "어깨 상한 x");
        Near(b.Y, a.Y, "어깨 상한 y");
        var c = RobotGeometry.Build(RobotShape.Articulated, 90, 6553.5, false).Tip;       // 팔꿈치는 70도(실제 놓기 자세)까지만
        var d = RobotGeometry.Build(RobotShape.Articulated, 90, 70, false).Tip;
        Near(d.Y, c.Y, "팔꿈치 상한");
        var e = RobotGeometry.Build(RobotShape.Articulated, 90, 69, false).Tip;
        Check.True(e.Y > d.Y, "70도 아래에서는 제한이 걸리지 않고 계속 움직인다");
        var low = RobotGeometry.Build(RobotShape.Articulated, 90, -50, false).Tip;        // 음수는 0도(수평)로
        var zero = RobotGeometry.Build(RobotShape.Articulated, 90, 0, false).Tip;
        Near(zero.Y, low.Y, "팔꿈치 하한");
    }

    [Test]
    public void Drawing_has_the_expected_parts()
    {
        foreach (var shape in new[] { RobotShape.Articulated, RobotShape.Scara })
        {
            var roles = RobotGeometry.Build(shape, 90, 20, false).Parts.Select(p => p.Role).ToList();
            foreach (var needed in new[] { PartRole.Conveyor, PartRole.Pallet, PartRole.Base, PartRole.Column, PartRole.Link, PartRole.Joint, PartRole.Hand })
                Check.True(roles.Contains(needed), $"{shape}에 {needed}가 있어야 한다");
            Check.Equal(2, roles.Count(r => r == PartRole.Finger));
        }
        Check.True(RobotGeometry.Build(RobotShape.Scara, 90, 20, false).Parts.Any(p => p.Role == PartRole.Axis), "스카라는 위아래 축이 보인다");
        Check.False(RobotGeometry.Build(RobotShape.Articulated, 90, 20, false).Parts.Any(p => p.Role == PartRole.Axis));
    }

    // ---- 투영 · 부드럽게 따라가기 ------------------------------------------------------------------------
    [Test]
    public void Projection_puts_farther_things_up_and_to_the_right()
    {
        var near = RobotGeometry.Project(1, 1, 1);          // z=+1: 앞쪽(보는 사람 쪽)
        var origin = RobotGeometry.Project(1, 0, 1);
        var far = RobotGeometry.Project(1, -1, 1);
        Check.True(far.Y > origin.Y && origin.Y > near.Y, "뒤로 갈수록 화면에서 위로");
        Check.True(far.X > origin.X && origin.X > near.X, "뒤로 갈수록 화면에서 오른쪽으로");
        Near(1, RobotGeometry.Project(1, 0, 1).X, "깊이 0이면 x 그대로");
        Near(1, RobotGeometry.Project(1, 0, 1).Y, "깊이 0이면 높이 그대로");
        Near(3, RobotGeometry.Project(3, 0, 0).X, "x는 그대로");
    }

    [Test]
    public void Smoothing_moves_toward_the_target_without_overshooting()
    {
        Near(10, Smoothing.Towards(10, 10, 0.016), "이미 목표면 그대로");
        double v = 0;
        double prev = 0;
        for (int i = 0; i < 100; i++)
        {
            v = Smoothing.Towards(v, 100, 0.016);
            Check.True(v >= prev && v <= 100, "목표를 넘지 않고 가까워지기만 한다");
            prev = v;
        }
        Check.True(v > 99, "충분히 시간이 지나면 목표에 닿는다");
        Near(0, Smoothing.Towards(0, 100, 0), "시간이 안 흘렀으면 안 움직인다");
        Near(0, Smoothing.Towards(0, 100, -1), "음수 시간은 무시한다");
    }

    [Test]
    public void Smoothing_speed_does_not_depend_on_frame_rate()
    {
        double one = Smoothing.Towards(0, 100, 0.1);                      // 0.1초를 한 번에
        double ten = 0;
        for (int i = 0; i < 10; i++) ten = Smoothing.Towards(ten, 100, 0.01);   // 0.01초씩 열 번
        Near(one, ten, "프레임 속도가 달라도 같은 속도", 1e-9);
    }

    [Test]
    public void Smoothing_ignores_unusable_numbers()
    {
        Check.Equal(5.0, Smoothing.Towards(5, double.NaN, 0.1));          // 목표가 이상하면 그대로 둔다
        Check.Equal(7.0, Smoothing.Towards(double.NaN, 7, 0.1));          // 현재가 이상하면 목표로 복구
        Check.Equal(5.0, Smoothing.Towards(5, double.PositiveInfinity, 0.1));
    }
}
