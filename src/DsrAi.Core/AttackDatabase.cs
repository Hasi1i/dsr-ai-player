using System.Text.Json;
using System.Text.Json.Serialization;

namespace DsrAi.Core;

public sealed record AttackHitboxWindow(float Start, float End, int BehaviorId);

public sealed record AttackTiming(
    int AnimId,
    float Duration,
    float FirstHitStart,
    float LastHitEnd,
    bool IsAoeOrJump,
    bool IsMultiHit,
    IReadOnlyList<AttackHitboxWindow> Hitboxes,
    bool IsProjectile = false);

/// <summary>
/// Holds millisecond-exact TAE (TimeAct Event) attack hitbox windows extracted directly
/// from DSR's chr/c2232.anibnd.dcx (Asylum Demon) and chr/c2500.anibnd.dcx (Hollows).
/// </summary>
public sealed class AttackDatabase
{
    public IReadOnlyDictionary<int, AttackTiming> AsylumDemonAttacks { get; }
    public IReadOnlyDictionary<int, AttackTiming> HollowAttacks { get; }

    public AttackDatabase(
        IReadOnlyDictionary<int, AttackTiming> asylumDemonAttacks,
        IReadOnlyDictionary<int, AttackTiming> hollowAttacks)
    {
        AsylumDemonAttacks = asylumDemonAttacks;
        HollowAttacks = hollowAttacks;
    }

    public bool TryGetAsylumDemonAttack(int animId, out AttackTiming timing) =>
        AsylumDemonAttacks.TryGetValue(animId, out timing!);

    public bool TryGetHollowAttack(int animId, out AttackTiming timing) =>
        HollowAttacks.TryGetValue(animId, out timing!);

    public static AttackDatabase LoadFromFile(string path)
    {
        using var fs = File.OpenRead(path);
        var raw = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, AttackDto>>>(
            fs,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException($"Failed to parse attack timings: {path}");

        return new AttackDatabase(
            ConvertMap(raw.GetValueOrDefault("c2232")),
            ConvertMap(raw.GetValueOrDefault("c2500")));
    }

    private static Dictionary<int, AttackTiming> ConvertMap(Dictionary<string, AttackDto>? src)
    {
        var dict = new Dictionary<int, AttackTiming>();
        if (src is null) return dict;
        foreach (var (_, v) in src)
        {
            dict[v.AnimId] = new AttackTiming(
                v.AnimId,
                v.Duration,
                v.FirstHitStart,
                v.LastHitEnd,
                v.IsAoeOrJump,
                v.IsMultiHit,
                v.Hitboxes.Select(h => new AttackHitboxWindow(h.Start, h.End, h.BehaviorId)).ToArray(),
                v.IsProjectile);
        }
        return dict;
    }

    private sealed class AttackDto
    {
        [JsonPropertyName("animId")] public int AnimId { get; set; }
        [JsonPropertyName("duration")] public float Duration { get; set; }
        [JsonPropertyName("firstHitStart")] public float FirstHitStart { get; set; }
        [JsonPropertyName("lastHitEnd")] public float LastHitEnd { get; set; }
        [JsonPropertyName("isAoeOrJump")] public bool IsAoeOrJump { get; set; }
        [JsonPropertyName("isMultiHit")] public bool IsMultiHit { get; set; }
        [JsonPropertyName("isProjectile")] public bool IsProjectile { get; set; }
        [JsonPropertyName("hitboxes")] public List<HitboxDto> Hitboxes { get; set; } = [];
    }

    private sealed class HitboxDto
    {
        public float Start { get; set; }
        public float End { get; set; }
        public int BehaviorId { get; set; }
    }
}
