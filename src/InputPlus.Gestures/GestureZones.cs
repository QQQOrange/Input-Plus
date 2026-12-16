namespace InputPlus.Gestures;

public enum ZoneState
{
    None = 0,
    InCorner = 1,
    InEdge = 2,
}

public enum ScreenCorner
{
    None = 0,
    TopLeft = 1,
    TopRight = 2,
    BottomLeft = 3,
    BottomRight = 4,
}

public enum ScreenEdge
{
    None = 0,
    Top = 1,
    Bottom = 2,
    Right = 3,
    Left = 4,
}

/// <summary>
/// Geometry/timing constants for corner and edge hover zones.  The defaults
/// live in <see cref="GestureContract"/> so the gesture contract stays the
/// single source of truth; <see cref="From"/> derives a zone view from it.
/// </summary>
public sealed record ZoneContract
{
    public int EnterPx { get; init; } = GestureContract.Default.CornerEnterPx;
    public int EdgeExitPx { get; init; } = GestureContract.Default.EdgeExitPx;
    public int CornerExitPx { get; init; } = GestureContract.Default.CornerExitPx;
    public int NearPx { get; init; } = GestureContract.Default.NearPx;
    public int CornerLeaveFirePx { get; init; } = GestureContract.Default.CornerLeaveFirePx;
    public int CornerBorrowMs { get; init; } = GestureContract.Default.CornerBorrowMs;
    public int EdgeSlidePx { get; init; } = GestureContract.Default.EdgeSlidePx;
    public int EdgeSlideMs { get; init; } = GestureContract.Default.EdgeSlideMs;

    public static ZoneContract Default { get; } = new();

    /// <summary>Zone view of a gesture contract (values already normalised).</summary>
    public static ZoneContract From(GestureContract contract)
    {
        ArgumentNullException.ThrowIfNull(contract);
        GestureContract c = contract.Normalize();
        return new ZoneContract
        {
            EnterPx = c.CornerEnterPx,
            EdgeExitPx = c.EdgeExitPx,
            CornerExitPx = c.CornerExitPx,
            NearPx = c.NearPx,
            CornerLeaveFirePx = c.CornerLeaveFirePx,
            CornerBorrowMs = c.CornerBorrowMs,
            EdgeSlidePx = c.EdgeSlidePx,
            EdgeSlideMs = c.EdgeSlideMs,
        };
    }

    /// <summary>Copy the zone numbers back onto a gesture contract.</summary>
    public GestureContract ApplyTo(GestureContract contract)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ZoneContract z = Normalize();
        return (contract with
        {
            CornerEnterPx = z.EnterPx,
            EdgeExitPx = z.EdgeExitPx,
            CornerExitPx = z.CornerExitPx,
            NearPx = z.NearPx,
            CornerLeaveFirePx = z.CornerLeaveFirePx,
            CornerBorrowMs = z.CornerBorrowMs,
            EdgeSlidePx = z.EdgeSlidePx,
            EdgeSlideMs = z.EdgeSlideMs,
        }).Normalize();
    }

    public ZoneContract Normalize() => this with
    {
        EnterPx = Math.Clamp(EnterPx, 1, 4096),
        EdgeExitPx = Math.Clamp(EdgeExitPx, 1, 4096),
        CornerExitPx = Math.Clamp(CornerExitPx, 1, 4096),
        NearPx = Math.Clamp(NearPx, 1, 4096),
        CornerLeaveFirePx = Math.Clamp(CornerLeaveFirePx, 1, 4096),
        CornerBorrowMs = Math.Clamp(CornerBorrowMs, 1, 5000),
        EdgeSlidePx = Math.Clamp(EdgeSlidePx, 1, 4096),
        EdgeSlideMs = Math.Clamp(EdgeSlideMs, 1, 5000),
    };
}

public sealed record ZoneReading(
    ZoneState State,
    ScreenCorner Corner,
    ScreenEdge Edge,
    bool FireCorner,
    bool FireEdge,
    bool CornerBorrowed,
    double TravelPx,
    long ElapsedUs);

/// <summary>
/// Corner and edge hover tracker over a screen rectangle.  Corners are entered
/// within EnterPx, kept with CornerExitPx hysteresis, and settled on leave:
/// leaving within CornerLeaveFirePx fires the corner action, and the corner
/// stays borrowable by a press for CornerBorrowMs.  Edges are matched in the
/// fixed order Top, Bottom, Right, Left, left with EdgeExitPx hysteresis, and
/// fire when the pointer slides EdgeSlidePx along the edge within EdgeSlideMs.
/// </summary>
public sealed class CornerEdgeTracker
{
    private readonly Bounds _screen;
    private readonly ZoneContract _contract;

    private ZoneState _state = ZoneState.None;
    private ScreenCorner _corner = ScreenCorner.None;
    private Vec2 _cornerEnterPoint;
    private long _cornerEnterUs;

    private ScreenCorner _leftCorner = ScreenCorner.None;
    private long _leftAtUs;
    private bool _hasLeft;

    private ScreenEdge _edge = ScreenEdge.None;
    private Vec2 _edgeEnterPoint;
    private long _edgeEnterUs;
    private bool _edgeFired;

    public CornerEdgeTracker(Bounds screen, ZoneContract? contract = null)
    {
        _screen = screen;
        _contract = (contract ?? ZoneContract.Default).Normalize();
    }

    public ZoneContract Contract => _contract;

    public ZoneState State => _state;

    public ScreenCorner LeftCorner => _leftCorner;

    public ScreenCorner CornerAt(Vec2 position)
    {
        int enter = _contract.EnterPx;
        bool left = position.X - _screen.MinX <= enter;
        bool right = _screen.MaxX - position.X <= enter;
        bool top = position.Y - _screen.MinY <= enter;
        bool bottom = _screen.MaxY - position.Y <= enter;
        if (top && left) return ScreenCorner.TopLeft;
        if (top && right) return ScreenCorner.TopRight;
        if (bottom && left) return ScreenCorner.BottomLeft;
        if (bottom && right) return ScreenCorner.BottomRight;
        return ScreenCorner.None;
    }

    /// <summary>Edge band lookup in the fixed order Top -&gt; Bottom -&gt; Right -&gt; Left.</summary>
    public ScreenEdge EdgeAt(Vec2 position)
    {
        int enter = _contract.EnterPx;
        if (position.Y - _screen.MinY <= enter) return ScreenEdge.Top;
        if (_screen.MaxY - position.Y <= enter) return ScreenEdge.Bottom;
        if (_screen.MaxX - position.X <= enter) return ScreenEdge.Right;
        if (position.X - _screen.MinX <= enter) return ScreenEdge.Left;
        return ScreenEdge.None;
    }

    public ZoneReading Move(Vec2 position, long atUs)
    {
        if (_state == ZoneState.InCorner)
        {
            double dx = Math.Abs(position.X - CornerX(_corner));
            double dy = Math.Abs(position.Y - CornerY(_corner));
            if (dx <= _contract.CornerExitPx && dy <= _contract.CornerExitPx)
            {
                return Reading(fireCorner: false, fireEdge: false, borrowed: false, travel: Vec2.Distance(position, _cornerEnterPoint), elapsed: atUs - _cornerEnterUs);
            }
            double leaveDisplacement = Vec2.Distance(position, _cornerEnterPoint);
            bool fire = leaveDisplacement <= _contract.CornerLeaveFirePx;
            _leftCorner = _corner;
            _leftAtUs = atUs;
            _hasLeft = true;
            _corner = ScreenCorner.None;
            _state = ZoneState.None;
            ZoneReading left = Reading(fire, fireEdge: false, borrowed: false, travel: leaveDisplacement, elapsed: atUs - _cornerEnterUs);
            return left with { Corner = _leftCorner };
        }

        if (_state == ZoneState.InEdge)
        {
            if (DistanceToEdge(position, _edge) > _contract.EdgeExitPx)
            {
                _state = ZoneState.None;
                _edge = ScreenEdge.None;
                _edgeFired = false;
            }
            else
            {
                double travel = TravelAlong(position, _edgeEnterPoint, _edge);
                long elapsed = atUs - _edgeEnterUs;
                bool fire = false;
                if (!_edgeFired && travel >= _contract.EdgeSlidePx && elapsed <= (long)_contract.EdgeSlideMs * 1000L)
                {
                    _edgeFired = true;
                    fire = true;
                }
                return Reading(fireCorner: false, fire, borrowed: false, travel, elapsed);
            }
        }

        ScreenCorner corner = CornerAt(position);
        if (corner != ScreenCorner.None)
        {
            _state = ZoneState.InCorner;
            _corner = corner;
            _cornerEnterPoint = position;
            _cornerEnterUs = atUs;
            return Reading(false, false, false, 0.0, 0);
        }

        ScreenEdge edge = EdgeAt(position);
        if (edge != ScreenEdge.None)
        {
            _state = ZoneState.InEdge;
            _edge = edge;
            _edgeEnterPoint = position;
            _edgeEnterUs = atUs;
            _edgeFired = false;
            return Reading(false, false, false, 0.0, 0);
        }

        return Reading(false, false, false, 0.0, 0);
    }

    /// <summary>
    /// Pointer press.  A press within CornerBorrowMs of leaving a corner borrows
    /// that corner (one shot).
    /// </summary>
    public ZoneReading Press(Vec2 position, long atUs)
    {
        if (_state == ZoneState.None && _hasLeft && _leftCorner != ScreenCorner.None
            && atUs - _leftAtUs <= (long)_contract.CornerBorrowMs * 1000L)
        {
            ScreenCorner borrowed = _leftCorner;
            _hasLeft = false;
            return Reading(false, false, true, 0.0, atUs - _leftAtUs) with { Corner = borrowed };
        }
        _hasLeft = false;
        return Reading(false, false, false, 0.0, 0);
    }

    public ZoneReading Release(Vec2 position, long atUs)
    {
        if (_state == ZoneState.InCorner)
        {
            _state = ZoneState.None;
            _leftCorner = _corner;
            _leftAtUs = atUs;
            _hasLeft = true;
            double displacement = Vec2.Distance(position, _cornerEnterPoint);
            ZoneReading reading = Reading(displacement <= _contract.CornerLeaveFirePx, false, false, displacement, atUs - _cornerEnterUs);
            _corner = ScreenCorner.None;
            return reading with { Corner = _leftCorner };
        }
        return Reading(false, false, false, 0.0, 0);
    }

    public void Reset()
    {
        _state = ZoneState.None;
        _corner = ScreenCorner.None;
        _leftCorner = ScreenCorner.None;
        _hasLeft = false;
        _edge = ScreenEdge.None;
        _edgeFired = false;
    }

    private double CornerX(ScreenCorner corner) =>
        corner is ScreenCorner.TopLeft or ScreenCorner.BottomLeft ? _screen.MinX : _screen.MaxX;

    private double CornerY(ScreenCorner corner) =>
        corner is ScreenCorner.TopLeft or ScreenCorner.TopRight ? _screen.MinY : _screen.MaxY;

    private double DistanceToEdge(Vec2 position, ScreenEdge edge) => edge switch
    {
        ScreenEdge.Top => Math.Abs(position.Y - _screen.MinY),
        ScreenEdge.Bottom => Math.Abs(_screen.MaxY - position.Y),
        ScreenEdge.Right => Math.Abs(_screen.MaxX - position.X),
        ScreenEdge.Left => Math.Abs(position.X - _screen.MinX),
        _ => double.PositiveInfinity,
    };

    private static double TravelAlong(Vec2 position, Vec2 origin, ScreenEdge edge) =>
        edge is ScreenEdge.Top or ScreenEdge.Bottom
            ? Math.Abs(position.X - origin.X)
            : Math.Abs(position.Y - origin.Y);

    private ZoneReading Reading(bool fireCorner, bool fireEdge, bool borrowed, double travel, long elapsed) =>
        new(_state, _corner, _edge, fireCorner, fireEdge, borrowed, travel, elapsed);
}
