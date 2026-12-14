using System.Text.Json;

namespace DsrAi.Input;

public sealed class KeyBindingPreset
{
    public string Description { get; set; } = "";
    public string MoveForward { get; set; } = "W";
    public string MoveBackward { get; set; } = "S";
    public string MoveLeft { get; set; } = "A";
    public string MoveRight { get; set; } = "D";
    public string WalkSlow { get; set; } = "LeftAlt";
    public string RollSprint { get; set; } = "Space";
    public string Interact { get; set; } = "E";
    public string UseItem { get; set; } = "R";
    public string TwoHand { get; set; } = "F";
    public string LockOn { get; set; } = "Q";
    public string LightAttack { get; set; } = "MouseLeft";
    public string HeavyAttackModifier { get; set; } = "LeftShift";
    public string Block { get; set; } = "MouseRight";
    public string SwitchRightWeapon { get; set; } = "RightArrow";
    public string SwitchLeftWeapon { get; set; } = "LeftArrow";
    public string SwitchItem { get; set; } = "DownArrow";
    public string MenuOpen { get; set; } = "Escape";
    public string MenuConfirm { get; set; } = "Enter";
    public string MenuCancel { get; set; } = "Backspace";
    public string MenuUnequip { get; set; } = "F";
    public string PauseHotkey { get; set; } = "F9";
    public string StopHotkey { get; set; } = "F10";
    public float MousePixelsPerRadian { get; set; } = 420f;
    public bool InvertMouseX { get; set; }
}

public sealed class KeyBindingConfig
{
    public string ActivePreset { get; set; } = "dsr_remastered";
    public Dictionary<string, KeyBindingPreset> Presets { get; set; } = new();

    public static KeyBindingPreset LoadPreset(string? configPath, string? presetOverride = null)
    {
        if (configPath is not null && File.Exists(configPath))
        {
            using var fs = File.OpenRead(configPath);
            var cfg = JsonSerializer.Deserialize<KeyBindingConfig>(fs, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
            });
            if (cfg is not null && cfg.Presets.Count > 0)
            {
                var key = string.IsNullOrWhiteSpace(presetOverride) ? cfg.ActivePreset : presetOverride;
                if (cfg.Presets.TryGetValue(key, out var preset))
                    return preset;
            }
        }
        return new KeyBindingPreset();
    }
}
