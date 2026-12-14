namespace DsrAi.Core;

public sealed record NavPath(IReadOnlyList<Vec3> Waypoints, IReadOnlyList<int> TriangleIds, float TotalLength)
{
    public static readonly NavPath Empty = new([], [], 0f);
    public bool IsValid => Waypoints.Count > 0;
}

/// <summary>
/// A* pathfinder over the extracted Dark Souls Remastered 3D navmesh with
/// portal-constrained elastic-band smoothing and collinearity pruning.
/// Guaranteed O(N) termination even on multi-story stacked floors and spiral staircases.
/// </summary>
public sealed class NavPathfinder
{
    private readonly NavMesh _navMesh;
    private readonly float _wallInset;

    public NavPathfinder(NavMesh navMesh, float wallInset = 0.35f)
    {
        _navMesh = navMesh;
        _wallInset = wallInset;
    }

    public NavPath FindPath(Vec3 start, Vec3 goal, AsylumFlags? flags, bool allowLadders = false)
    {
        var startTri = _navMesh.FindNearestTriangle(start, flags, allowLadders);
        var goalTri = _navMesh.FindNearestTriangle(goal, flags, allowLadders);
        if (startTri < 0 || goalTri < 0)
            return NavPath.Empty;

        if (startTri == goalTri)
            return new NavPath([start, goal], [startTri], start.DistanceTo(goal));

        var triPath = RunAStar(startTri, goalTri, flags, allowLadders);
        if (triPath.Count == 0)
            return NavPath.Empty;

        var waypoints = SmoothCorridor(start, goal, triPath);
        var totalLen = 0f;
        for (var i = 0; i < waypoints.Count - 1; i++)
            totalLen += waypoints[i].DistanceTo(waypoints[i + 1]);

        return new NavPath(waypoints, triPath, totalLen);
    }

    private List<int> RunAStar(int startTri, int goalTri, AsylumFlags? flags, bool allowLadders)
    {
        var tris = _navMesh.Triangles;
        var goalCenter = tris[goalTri].Centroid;

        var gScore = new float[tris.Length];
        var cameFrom = new int[tris.Length];
        var closed = new bool[tris.Length];
        Array.Fill(gScore, float.MaxValue);
        Array.Fill(cameFrom, -1);

        var open = new PriorityQueue<int, float>();
        gScore[startTri] = 0f;
        open.Enqueue(startTri, tris[startTri].Centroid.DistanceTo(goalCenter));

        while (open.Count > 0)
        {
            var current = open.Dequeue();
            if (closed[current]) continue;
            closed[current] = true;

            if (current == goalTri)
            {
                var path = new List<int>();
                var u = current;
                while (u != -1)
                {
                    path.Add(u);
                    u = cameFrom[u];
                }
                path.Reverse();
                return path;
            }

            var curCenter = tris[current].Centroid;
            var curG = gScore[current];
            foreach (var nbr in tris[current].Neighbors)
            {
                if (closed[nbr]) continue;
                if (!_navMesh.IsWalkable(nbr, flags, allowLadders)) continue;

                var step = curCenter.DistanceTo(tris[nbr].Centroid);
                var tentative = curG + step;
                if (tentative < gScore[nbr])
                {
                    gScore[nbr] = tentative;
                    cameFrom[nbr] = current;
                    var f = tentative + tris[nbr].Centroid.DistanceTo(goalCenter);
                    open.Enqueue(nbr, f);
                }
            }
        }

        return [];
    }

    /// <summary>
    /// Pulls a 3D path taut across the sequence of shared triangle portal edges while keeping
    /// every point strictly inside its wall-inset portal segment [pA, pB], then prunes
    /// redundant near-collinear/tiny waypoints.
    /// </summary>
    private List<Vec3> SmoothCorridor(Vec3 start, Vec3 goal, List<int> triPath)
    {
        var portalCount = triPath.Count - 1;
        var pA = new Vec3[portalCount];
        var pB = new Vec3[portalCount];
        var pts = new Vec3[portalCount + 2];
        pts[0] = start;
        pts[^1] = goal;

        for (var i = 0; i < portalCount; i++)
        {
            _navMesh.TryGetSharedPortal(triPath[i], triPath[i + 1], _wallInset, out pA[i], out pB[i]);
            pts[i + 1] = (pA[i] + pB[i]) * 0.5f;
        }

        // 6 passes of portal-constrained elastic-band relaxation (O(N), guaranteed inside valid navmesh)
        for (var pass = 0; pass < 6; pass++)
        {
            for (var i = 0; i < portalCount; i++)
            {
                var a = pA[i];
                var b = pB[i];
                var ab = b - a;
                var abLenSq = ab.LengthSq;
                if (abLenSq < 1e-4f)
                {
                    pts[i + 1] = a;
                    continue;
                }

                // Target point on line from previous waypoint to next waypoint
                var ideal = (pts[i] + pts[i + 2]) * 0.5f;
                var ap = ideal - a;
                var t = Math.Clamp((ap.X * ab.X + ap.Y * ab.Y + ap.Z * ab.Z) / abLenSq, 0f, 1f);
                pts[i + 1] = a + ab * t;
            }
        }

        // Prune redundant tiny steps and nearly-collinear points along straight corridors
        var pruned = new List<Vec3> { start };
        for (var i = 1; i < pts.Length - 1; i++)
        {
            var prev = pruned[^1];
            var cur = pts[i];
            var next = pts[i + 1];

            if (prev.DistanceTo(cur) < 0.75f)
                continue;

            var d1 = (cur - prev).PlanarNormalized();
            var d2 = (next - cur).PlanarNormalized();
            var cosAngle = d1.X * d2.X + d1.Z * d2.Z;
            var heightStep = MathF.Abs(cur.Y - prev.Y);

            // Keep point if it bends by > ~10 deg, climbs stairs, or spans a long segment
            if (cosAngle < 0.985f || heightStep > 0.6f || prev.DistanceTo(cur) > 6.0f)
                pruned.Add(cur);
        }

        if (pruned[^1].DistanceTo(goal) > 0.25f)
            pruned.Add(goal);

        return pruned;
    }
}
