using System.Text.Json;
using System.Text.Json.Serialization;

namespace DsrAi.Core;

public sealed class NavTriangle
{
    public int Id { get; init; }
    public string Tile { get; init; } = "";
    public int V0 { get; init; }
    public int V1 { get; init; }
    public int V2 { get; init; }
    public Vec3 Centroid { get; init; }
    public int Flags { get; init; }
    public int[] Neighbors { get; init; } = [];
}

public sealed record DynamicBlocker(string Name, Vec3 Center, float Radius, Func<AsylumFlags, bool> IsBlocked);

public sealed class NavMesh
{
    private readonly int _unwalkableMask;
    private readonly int _ladderBit;

    public Vec3[] Vertices { get; }
    public NavTriangle[] Triangles { get; }
    public IReadOnlyList<DynamicBlocker> DynamicBlockers { get; }

    public NavMesh(Vec3[] vertices, NavTriangle[] triangles, int unwalkableMask, int ladderBit)
    {
        Vertices = vertices;
        Triangles = triangles;
        _unwalkableMask = unwalkableMask;
        _ladderBit = ladderBit;

        DynamicBlockers =
        [
            // Always blocked unless flag enabled
            new("F2WestDoor", AsylumConstants.F2WestDoorBlocker, 1.6f, f => !f.F2WestDoorUnlocked),
            new("ShortcutDoor", AsylumConstants.ShortcutDoorBlocker, 1.6f, f => !f.ShortcutDoorUnlocked),
            new("CellDoor", new Vec3(-13.75f, 185.00f, -42.45f), 1.3f, f => !f.CellDoorUnlocked),
            new("BoulderWall", AsylumConstants.BoulderWall, 1.8f, f => !f.BoulderWallSmashed),
            new("F2EastDoor", new Vec3(-8.00f, 208.40f, -8.65f), 1.5f, f => !f.F2EastDoorUnlocked),
            new("ExitDoors", AsylumConstants.ExitDoors, 1.8f, f => !f.ExitDoorsUnlocked),
            // Double doors stay blocked once sealed after escaping through left iron gate, until boss dies
            new("DoubleDoors", AsylumConstants.DoubleDoors, 1.6f, f => f.LeftIronGateEscaped && !f.AsylumDemonDefeated),
        ];
    }

    public static NavMesh LoadFromFile(string path)
    {
        using var fs = File.OpenRead(path);
        var dto = JsonSerializer.Deserialize<NavMeshDto>(fs, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
        }) ?? throw new InvalidDataException($"Failed to parse navmesh file: {path}");

        var verts = new Vec3[dto.Vertices.Count];
        for (var i = 0; i < dto.Vertices.Count; i++)
        {
            var v = dto.Vertices[i];
            verts[i] = new Vec3(v[0], v[1], v[2]);
        }

        var tris = new NavTriangle[dto.Triangles.Count];
        for (var i = 0; i < dto.Triangles.Count; i++)
        {
            var t = dto.Triangles[i];
            tris[i] = new NavTriangle
            {
                Id = t.Id,
                Tile = t.Tile,
                V0 = t.V[0],
                V1 = t.V[1],
                V2 = t.V[2],
                Centroid = new Vec3(t.C[0], t.C[1], t.C[2]),
                Flags = t.Flags,
                Neighbors = [.. t.Nbrs],
            };
        }

        var mask = dto.FlagBits.Wall | dto.FlagBits.Hole | dto.FlagBits.Disable | dto.FlagBits.Degenerate;
        return new NavMesh(verts, tris, mask, dto.FlagBits.Ladder);
    }

    public bool IsWalkable(int triId, AsylumFlags? flags, bool allowLadders = false)
    {
        var t = Triangles[triId];
        if ((t.Flags & _unwalkableMask) != 0) return false;
        if (!allowLadders && (t.Flags & _ladderBit) != 0) return false;

        if (flags is not null)
        {
            var c = t.Centroid;
            foreach (var b in DynamicBlockers)
            {
                if (!b.IsBlocked(flags)) continue;
                var dx = c.X - b.Center.X;
                var dy = c.Y - b.Center.Y;
                var dz = c.Z - b.Center.Z;
                if (dx * dx + dy * dy + dz * dz < b.Radius * b.Radius)
                    return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Finds the closest walkable triangle to a 3D world point, weighting vertical (Y) distance
    /// 3x so stacked floors in Undead Asylum (cellar vs courtyard vs F2 balcony) never mix.
    /// </summary>
    public int FindNearestTriangle(Vec3 pos, AsylumFlags? flags, bool allowLadders = false)
    {
        var bestId = -1;
        var bestScore = float.MaxValue;
        for (var i = 0; i < Triangles.Length; i++)
        {
            if (!IsWalkable(i, flags, allowLadders)) continue;
            var c = Triangles[i].Centroid;
            var dx = c.X - pos.X;
            var dy = (c.Y - pos.Y) * 3.5f;
            var dz = c.Z - pos.Z;
            var score = dx * dx + dy * dy + dz * dz;
            if (score < bestScore)
            {
                bestScore = score;
                bestId = i;
            }
        }
        return bestId;
    }

    /// <summary>
    /// Returns the shared portal edge (left, right) between two neighboring triangles,
    /// shrunk slightly inward from the wall endpoints so agents stay centered in corridors.
    /// </summary>
    public bool TryGetSharedPortal(int triA, int triB, float wallInset, out Vec3 pA, out Vec3 pB)
    {
        var a = Triangles[triA];
        var b = Triangles[triB];
        ReadOnlySpan<Vec3> va = [Vertices[a.V0], Vertices[a.V1], Vertices[a.V2]];
        ReadOnlySpan<Vec3> vb = [Vertices[b.V0], Vertices[b.V1], Vertices[b.V2]];

        var matchCount = 0;
        Vec3 m0 = Vec3.Zero, m1 = Vec3.Zero;
        const float epsSq = 0.28f * 0.28f;

        for (var i = 0; i < 3; i++)
        {
            for (var j = 0; j < 3; j++)
            {
                if ((va[i] - vb[j]).LengthSq <= epsSq)
                {
                    var mid = (va[i] + vb[j]) * 0.5f;
                    if (matchCount == 0)
                    {
                        m0 = mid;
                        matchCount = 1;
                    }
                    else if ((mid - m0).LengthSq > 0.01f)
                    {
                        m1 = mid;
                        matchCount = 2;
                        break;
                    }
                }
            }
            if (matchCount == 2) break;
        }

        if (matchCount < 2)
        {
            pA = (a.Centroid + b.Centroid) * 0.5f;
            pB = pA;
            return false;
        }

        // Inset endpoints slightly toward the portal midpoint to avoid clipping walls/doorframes
        var edge = m1 - m0;
        var len = edge.Length;
        if (len > wallInset * 2.4f)
        {
            var dir = edge * (1f / len);
            pA = m0 + dir * wallInset;
            pB = m1 - dir * wallInset;
        }
        else
        {
            var mid = (m0 + m1) * 0.5f;
            pA = mid;
            pB = mid;
        }
        return true;
    }

    private sealed class NavMeshDto
    {
        [JsonPropertyName("vertices")] public List<float[]> Vertices { get; set; } = [];
        [JsonPropertyName("triangles")] public List<TriDto> Triangles { get; set; } = [];
        [JsonPropertyName("flagBits")] public FlagBitsDto FlagBits { get; set; } = new();
    }

    private sealed class TriDto
    {
        [JsonPropertyName("id")] public int Id { get; set; }
        [JsonPropertyName("tile")] public string Tile { get; set; } = "";
        [JsonPropertyName("v")] public int[] V { get; set; } = [];
        [JsonPropertyName("c")] public float[] C { get; set; } = [];
        [JsonPropertyName("flags")] public int Flags { get; set; }
        [JsonPropertyName("nbrs")] public List<int> Nbrs { get; set; } = [];
    }

    private sealed class FlagBitsDto
    {
        public int Wall { get; set; }
        public int Hole { get; set; }
        public int Disable { get; set; }
        public int Ladder { get; set; }
        public int Door { get; set; }
        public int Exit { get; set; }
        public int Degenerate { get; set; }
    }
}
