namespace DsrAi.RL;

public enum CombatAction
{
    ApproachTarget = 0,
    CircleRight = 1,
    CircleLeft = 2,
    RetreatAway = 3,
    GuardStrafe = 4,
    LightAttack = 5,
    RollForwardRight = 6,
    RollForwardLeft = 7,
    RollAway = 8,
    DrinkEstus = 9,
}

public static class CombatActionInfo
{
    public const int Count = 10;
    public static string Name(int idx) => ((CombatAction)idx).ToString();
}
