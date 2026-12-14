using DsrAi.Core;
using DsrAi.Input;

namespace DsrAi.Brain;

/// <summary>
/// Follows smoothed A* paths across the extracted DSR navmesh, automatically replanning
/// when target/flags change, when off-path, or after an anti-stuck maneuver.
/// </summary>
public sealed class NavigationBehavior
{
    private readonly NavPathfinder _pathfinder;
    private readonly CameraSteerer _steerer;

    private NavPath _currentPath = NavPath.Empty;
    private int _waypointIndex;
    private Vec3 _plannedGoal;
    private double _lastPlanTime = -999;
    private int _lastUnstuckCount;

    public Vec3? CurrentWaypoint =>
        _currentPath.IsValid && _waypointIndex < _currentPath.Waypoints.Count
            ? _currentPath.Waypoints[_waypointIndex]
            : null;

    public int RemainingWaypoints =>
        _currentPath.IsValid ? Math.Max(0, _currentPath.Waypoints.Count - _waypointIndex) : 0;

    public NavigationBehavior(NavPathfinder pathfinder, CameraSteerer steerer)
    {
        _pathfinder = pathfinder;
        _steerer = steerer;
    }

    public void ClearPath()
    {
        _currentPath = NavPath.Empty;
        _waypointIndex = 0;
        _lastPlanTime = -999;
    }

    public ControlCommand NavigateTo(
        GameSnapshot snap,
        Vec3 goal,
        float dtSeconds,
        bool sprint = true,
        bool block = false,
        float arrivalRadius = 1.0f,
        bool directFallback = true)
    {
        var pos = snap.Player.Position;
        var now = snap.TimestampSeconds;

        // Close enough to walk straight to exact destination
        if (pos.PlanarDistanceTo(goal) <= Math.Max(arrivalRadius, 2.2f) && MathF.Abs(pos.Y - goal.Y) < 2.2f)
        {
            return _steerer.SteerToward(snap, goal, dtSeconds, sprint: false, block: block);
        }

        var needReplan =
            !_currentPath.IsValid
            || _waypointIndex >= _currentPath.Waypoints.Count
            || _plannedGoal.DistanceTo(goal) > 1.5f
            || (now - _lastPlanTime) > 3.5
            || _steerer.UnstuckCount != _lastUnstuckCount;

        if (!needReplan && CurrentWaypoint.HasValue && pos.DistanceTo(CurrentWaypoint.Value) > 12f)
            needReplan = true;

        if (needReplan)
        {
            _lastUnstuckCount = _steerer.UnstuckCount;
            _plannedGoal = goal;
            _lastPlanTime = now;
            _currentPath = _pathfinder.FindPath(pos, goal, snap.Flags);
            _waypointIndex = _currentPath.Waypoints.Count > 1 ? 1 : 0;
        }

        if (!_currentPath.IsValid)
        {
            return directFallback
                ? _steerer.SteerToward(snap, goal, dtSeconds, sprint: sprint, block: block)
                : ControlCommand.Idle;
        }

        // Advance past reached waypoints
        while (_waypointIndex < _currentPath.Waypoints.Count - 1)
        {
            var wp = _currentPath.Waypoints[_waypointIndex];
            var planar = pos.PlanarDistanceTo(wp);
            var vert = MathF.Abs(pos.Y - wp.Y);
            if (planar < 1.15f && vert < 2.5f)
                _waypointIndex++;
            else
                break;
        }

        var target = _currentPath.Waypoints[_waypointIndex];
        var isFinal = _waypointIndex == _currentPath.Waypoints.Count - 1;
        var shouldSprint = sprint && (!isFinal || pos.PlanarDistanceTo(target) > 3.0f);
        return _steerer.SteerToward(snap, target, dtSeconds, sprint: shouldSprint, block: block);
    }
}
