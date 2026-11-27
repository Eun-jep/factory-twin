namespace FactoryHmi.Operations;

public enum RobotShape { Articulated, Scara }

public readonly record struct Point2(double X, double Y);

/// <summary>그림의 부품 종류. 화면은 이 종류에 따라 색과 그리는 순서를 정한다.</summary>
public enum PartRole { Conveyor, Pallet, Base, Column, Link, Joint, Axis, Hand, Finger }

/// <summary>그림의 부품 하나: 두께가 있는 선분(Joint는 A가 중심인 원). 좌표는 "세계 단위"이고 y가 위쪽이다.</summary>
public sealed record DrawPart(PartRole Role, Point2 A, Point2 B, double Width);

public sealed record RobotDrawing(RobotShape Shape, IReadOnlyList<DrawPart> Parts, Point2 Tip);

/// <summary>
/// 설비 카드에 그리는 로봇 그림의 계산. 화면(WPF)과 무관한 순수 함수라 시험할 수 있다.
///
/// 웹 3D 화면(web/robot_math.js, web/scene.js)과 같은 규칙을 따른다:
///  - 관절 1 = 어깨 회전(좌우). 서버 값 90도가 정면이고, 130도는 컨베이어 쪽(뒤), 50도는 팔레트 쪽(앞)으로 40도 돈다.
///  - 관절 2 = 팔꿈치 숙임. 값이 클수록 수평에서 아래로 숙인다.
///  - 설비 이름 끝 번호가 홀수면 관절 팔, 짝수면 스카라 팔 (서버는 모양을 모르고 화면이 정하는 규칙이다).
///  - 스카라 팔은 같은 지점에 닿도록 두 마디의 각도를 역운동학으로 구한다.
///
/// 3D 장면을 "비스듬한 투영"으로 평평하게 펴서 그린다: 앞에서 약간 위쪽 옆에서 보는 것처럼, 뒤로 멀어질수록 오른쪽 위로 간다.
/// </summary>
public static class RobotGeometry
{
    public const double Deg = Math.PI / 180;

    // 웹 3D(scene.js)와 같은 치수
    public const double ArticulatedArm = 2.4;
    public const double ScaraL1 = 1.15;
    public const double ScaraL2 = 1.0;
    private const double ScaraDrop = 0.4;
    private const double BaseHeight = 0.3;
    private const double ArticulatedElbowHeight = 2.4;     // 받침 0.3 + 팔꿈치 2.1
    private const double ScaraArmHeight = 1.7;             // 받침 0.3 + 1.4
    private const double ConveyorAway = 0.9;               // 컨베이어는 뒤쪽(-z) 0.9
    private const double PalletToward = 0.55;              // 팔레트는 앞쪽(+z)

    // 비스듬한 투영: 뒤로 한 단위 가면 화면에서 (K cosθ, K sinθ)만큼 오른쪽 위로 간다
    private const double ObliqueK = 0.5;
    private static readonly double ObliqueAngle = 35 * Deg;

    /// <summary>그림이 항상 들어가는 고정 범위(세계 단위). 화면은 이 범위를 칸에 맞춰 늘려 그려서 팔이 움직여도 크기가 안 변한다.</summary>
    public static readonly (double MinX, double MaxX, double MinY, double MaxY) Frame = (-1.5, 3.5, -0.7, 3.4);

    /// <summary>팔꿈치 숙임의 상한(도). 설비가 실제로 쓰는 범위(대기 20 ~ 놓기 70)까지만 그린다.</summary>
    public const double MaxElbowDegrees = 70;

    /// <summary>설비 이름 끝 번호가 홀수면 관절 팔, 짝수면 스카라 팔. 번호가 없으면 관절 팔.</summary>
    public static RobotShape ShapeForName(string name)
    {
        int end = name.TrimEnd().Length;
        int start = end;
        while (start > 0 && char.IsAsciiDigit(name[start - 1])) start--;
        if (start == end) return RobotShape.Articulated;
        return long.Parse(name[start..end]) % 2 == 0 ? RobotShape.Scara : RobotShape.Articulated;
    }

    /// <summary>세계 좌표 (x 오른쪽, z 앞쪽(보는 사람 쪽), y 위)를 화면 평면 좌표로 바꾼다.</summary>
    public static Point2 Project(double x, double z, double y)
    {
        double away = -z;                                  // 뒤로 멀어진 정도
        return new Point2(x + ObliqueK * away * Math.Cos(ObliqueAngle), y + ObliqueK * away * Math.Sin(ObliqueAngle));
    }

    /// <summary>
    /// 관절 값(도)과 집게 상태로 그림을 만든다. 서버 값이 이상해도 그림이 칸 밖으로 나가지 않도록
    /// 어깨는 정면 ±90도, 팔꿈치는 0~70도로 제한한다.
    /// </summary>
    public static RobotDrawing Build(RobotShape shape, double joint1Degrees, double joint2Degrees, bool gripperClosed)
    {
        double yawDeg = Math.Clamp(double.IsFinite(joint1Degrees) ? joint1Degrees - 90 : 0, -90, 90);
        double downDeg = Math.Clamp(double.IsFinite(joint2Degrees) ? joint2Degrees : 20, 0, MaxElbowDegrees);
        double yaw = yawDeg * Deg;
        double down = downDeg * Deg;

        var parts = new List<DrawPart>();
        Context(parts);

        Point2 tip;
        if (shape == RobotShape.Scara)
            tip = BuildScara(parts, yaw, -down, gripperClosed);
        else
            tip = BuildArticulated(parts, yaw, down, gripperClosed);
        return new RobotDrawing(shape, parts, tip);
    }

    /// <summary>바닥에 놓인 컨베이어(뒤)와 팔레트(앞): 로봇이 어디를 집고 어디에 놓는지 보이게 한다.</summary>
    private static void Context(List<DrawPart> parts)
    {
        parts.Add(new DrawPart(PartRole.Conveyor, Project(-1.2, -ConveyorAway, 0.27), Project(2.8, -ConveyorAway, 0.27), 0.16));
        parts.Add(new DrawPart(PartRole.Pallet, Project(0.25, PalletToward, 0.12), Project(1.05, PalletToward, 0.12), 0.24));
        parts.Add(new DrawPart(PartRole.Base, Project(-0.7, 0, 0.16), Project(0.7, 0, 0.16), 0.3));
    }

    // 관절 팔: 높은 기둥 위의 팔꿈치에서 팔이 yaw 방향으로 뻗고, 숙인 만큼 아래로 내려간다.
    private static Point2 BuildArticulated(List<DrawPart> parts, double yaw, double down, bool closed)
    {
        double reach = ArticulatedArm * Math.Cos(down);               // 수평으로 닿는 거리
        double dropY = ArticulatedArm * Math.Sin(down);
        var pivot = Project(0, 0, ArticulatedElbowHeight);
        double tx = reach * Math.Cos(yaw), tz = -reach * Math.Sin(yaw);   // 방향 (cos a, -sin a): +yaw는 뒤쪽(컨베이어)으로
        double ty = ArticulatedElbowHeight - dropY;
        var tip = Project(tx, tz, ty);

        parts.Add(new DrawPart(PartRole.Column, Project(0, 0, BaseHeight), Project(0, 0, ArticulatedElbowHeight - 0.1), 0.5));
        parts.Add(new DrawPart(PartRole.Link, pivot, tip, 0.3));
        parts.Add(new DrawPart(PartRole.Joint, pivot, pivot, 0.55));
        Hand(parts, tx, tz, ty, yaw, closed, axisHeight: 0);
        return tip;
    }

    // 스카라 팔: 짧은 기둥 위에서 마디 두 개가 수평으로 돌고, 집게는 위아래로 움직이는 축 끝에 달린다.
    private static Point2 BuildScara(List<DrawPart> parts, double yaw, double pitch, bool closed)
    {
        var (shoulderYaw, elbowYaw, drop) = ScaraPose(yaw, pitch);
        double x1 = ScaraL1 * Math.Cos(shoulderYaw), z1 = -ScaraL1 * Math.Sin(shoulderYaw);
        double second = shoulderYaw + elbowYaw;                       // 둘째 마디의 방향
        double x2 = x1 + ScaraL2 * Math.Cos(second), z2 = z1 - ScaraL2 * Math.Sin(second);
        double handY = ScaraArmHeight - 0.3 - drop;                   // 집게 높이: 내려가면 낮아진다

        var shoulder = Project(0, 0, ScaraArmHeight);
        var elbow = Project(x1, z1, ScaraArmHeight);
        var tip = Project(x2, z2, handY);

        parts.Add(new DrawPart(PartRole.Column, Project(0, 0, BaseHeight), Project(0, 0, ScaraArmHeight - 0.15), 0.75));
        parts.Add(new DrawPart(PartRole.Link, shoulder, elbow, 0.26));
        parts.Add(new DrawPart(PartRole.Link, elbow, Project(x2, z2, ScaraArmHeight - 0.14), 0.24));
        parts.Add(new DrawPart(PartRole.Joint, shoulder, shoulder, 0.45));
        parts.Add(new DrawPart(PartRole.Joint, elbow, elbow, 0.4));
        Hand(parts, x2, z2, handY, second, closed, axisHeight: 0.9);
        return tip;
    }

    // 집게: 손 끝에서 아래로 내려오는 손가락 두 개. 쥐면 사이가 좁아진다. 스카라는 위로 올라가는 축이 보인다.
    private static void Hand(List<DrawPart> parts, double x, double z, double y, double armYaw, bool closed, double axisHeight)
    {
        double gap = closed ? 0.1 : 0.34;
        double px = Math.Sin(armYaw), pz = Math.Cos(armYaw);          // 팔 방향에 수직인 수평 방향
        if (axisHeight > 0)
            parts.Add(new DrawPart(PartRole.Axis, Project(x, z, y), Project(x, z, y + axisHeight), 0.1));
        parts.Add(new DrawPart(PartRole.Hand, Project(x - px * 0.3, z - pz * 0.3, y), Project(x + px * 0.3, z + pz * 0.3, y), 0.14));
        foreach (int side in new[] { -1, 1 })
        {
            double fx = x + side * px * gap / 2, fz = z + side * pz * gap / 2;
            parts.Add(new DrawPart(PartRole.Finger, Project(fx, fz, y), Project(fx, fz, y - 0.5), 0.09));
        }
    }

    /// <summary>
    /// 스카라 팔의 관절 각도 (web/robot_math.js scaraPose와 같은 계산): 관절 팔이 닿을 같은 지점에 두 마디가 닿도록
    /// 역운동학으로 구한다. yaw는 목표 방향(라디안), pitch는 팔꿈치 숙임(음수, 숙일수록 작다).
    /// 반환: 첫째 마디 방향, 둘째 마디가 꺾인 각도, 집게가 내려가는 깊이.
    /// </summary>
    public static (double ShoulderYaw, double ElbowYaw, double Drop) ScaraPose(double yaw, double pitch)
    {
        double down = Math.Max(0, -pitch);
        double wanted = ArticulatedArm * Math.Cos(down);
        double lo = Math.Abs(ScaraL1 - ScaraL2) + 1e-6, hi = ScaraL1 + ScaraL2;
        double reach = Math.Min(hi, Math.Max(lo, wanted));            // 마디 길이로 닿을 수 있는 범위로 제한
        double cosElbow = (reach * reach - ScaraL1 * ScaraL1 - ScaraL2 * ScaraL2) / (2 * ScaraL1 * ScaraL2);
        double bend = -Math.Acos(Math.Clamp(cosElbow, -1, 1));        // 팔꿈치는 안쪽(-)으로 꺾는다
        double lead = Math.Atan2(ScaraL2 * Math.Sin(bend), ScaraL1 + ScaraL2 * Math.Cos(bend));
        double t = Math.Clamp((down / Deg - 20) / 45, 0, 1);          // 20도(대기)~65도(놓기)를 0~1로
        return (yaw - lead, bend, ScaraDrop * t);
    }
}

/// <summary>화면이 값을 목표로 부드럽게 따라가게 하는 계산 (web/robot_math.js smoothTowards와 같다).</summary>
public static class Smoothing
{
    /// <summary>
    /// 서버 값은 0.5초마다 오므로 그대로 그리면 팔이 뚝뚝 끊긴다. 매 프레임 목표에 조금씩 다가가게 한다(지수 감쇠).
    /// dt는 지난 프레임 이후 시간(초)이라 프레임 속도가 달라도 같은 속도로 따라간다.
    /// </summary>
    public static double Towards(double current, double target, double dt, double rate = 8)
    {
        if (!double.IsFinite(target)) return current;
        if (!double.IsFinite(current)) return target;
        return current + (target - current) * (1 - Math.Exp(-rate * Math.Max(0, dt)));
    }
}
