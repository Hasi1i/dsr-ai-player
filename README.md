# Dark Souls Remastered Autonomous AI (`dsr-ai-player`)

An autonomous real-time AI built in C# (.NET 10) that plays **Dark Souls Remastered** by itself.

**Current Milestone:** Complete the entire **Northern Undead Asylum** tutorial from the starting cell through defeating the **Asylum Demon** (with the balcony plunging attack) and getting carried by the **Giant Crow to Firelink Shrine** (`m10_02_00_00`).

---

## Architecture

1. **Game Asset Extraction (`tools/extract_asylum_data.py`)** — Uses Soulstruct (read-only) to extract directly from your local DSR Steam install:
   - `data/asylum_navmesh.json`: The actual stitched 20-tile Undead Asylum navigation mesh (2,049 vertices, 2,706 triangles, world-space coordinates).
   - `data/asylum_landmarks.json`: Exact MSB coordinates for doors, bonfires, ladders, pickups, Oscar, Asylum Demon, and trigger regions.
   - `data/attack_timings.json`: Millisecond-exact TAE (TimeAct Event) hitbox windows for every Asylum Demon (`c2232`) and Hollow (`c2500`) attack.
2. **Real-Time Memory Telemetry (`DsrAi.Memory`)** — Strictly **read-only** (`PROCESS_VM_READ`, zero memory writes, zero modified game files):
   - Combines `SoulMemory` (event flags, inventory, player position/HP) with verified AOB scans for `WorldChrManImp`, `ChrFollowCam`, `LockTgtManImp` (`+0x1430` live Lock-On state), `GameDataMan`, and `MenuMan`.
   - Reads enemy positions, HP, facing angles, and tracks per-enemy animation elapsed time at 60 Hz.
3. **NavMesh A* + 3D Elastic-Band Portal Smoother (`DsrAi.Core`)**:
   - Runs A* over the extracted navmesh with dynamic flag-gated door blockers (Cell Door, Boulder Wall, F2 East/West Doors, Shortcut Door, Boss Double Doors, Giant Exit Doors).
   - Applies guaranteed `O(N)` 3D elastic-band portal relaxation for smooth, corner-free corridor movement across stacked floors.
4. **Input & Self-Calibrating Steering (`DsrAi.Input`)**:
   - Win32 `SendInput` using hardware scan codes + relative mouse deltas (no kernel drivers required).
   - Auto-calibrates camera yaw from movement velocity if camera memory is unavailable, auto-detects inverted mouse X, and includes rolling anti-stuck recovery.
   - Configurable keybindings in `config/keybindings.json` (`dsr_remastered` and `ptde_classic` presets).
5. **Trained PPO Neural Combat Engine (`DsrAi.RL`)**:
   - Pure-C# **Split Actor-Critic MLP** (`26 → 96 [Tanh] → 96 [Tanh] → 10 actions / 1 value`, 24,875 parameters, `< 0.02 ms` inference) trained with authentic **PPO-Clip + GAE-λ + Adam** (with global gradient-norm clipping and best-checkpoint retention).
   - Shared 26-dimensional observation vector (`CombatFeatureExtractor`) encodes HP/Stamina/Estus ratios, equipment stance, target distance/rear-arc angles, exact extracted TAE hitbox timing (`c2232.tae` / `c2500.tae`), dodge/recovery windows, AoE jump flags, wall clearances, and nearby enemy count.
   - Trained across randomized **Asylum Demon Boss**, **Corridor Hollow 1v1**, and **Corridor Hollow 2v1** scenarios with realistic DS1 R1 startup windup, hitstun/stagger, Hollow shield-deflect bounces, Boss close-Estus punishes, Butt-Slam shockwaves, hitless clear bonuses, and low-HP starts — achieving **96.7% Asylum Demon win rate (87% hitless, 100% safe-distance heals at ~8.2m avg spacing + back-to-back double-chug Estus)**, **100% Hollow 1v1** (82% avg hitless, 1.4 shield blocks/fight), and **96.7% Hollow 2v1** with shield-blocking (`GuardStrafe`) on non-boss enemies and proactive `LockTgtManImp`-backed camera Lock-On (saved to `models/combat_policy.json` + `models/training_log.json`).
   - **Double-Chug Estus (`AsylumConstants.ShouldDoubleChugEstus`):** When at least 2 flasks remain and a single `+0` Estus (`+300 HP`) won't restore HP above 90%, chains two sips back-to-back mid-animation to skip flask pull-out/stow frames.
   - **Two-Stage Kinematic Arrow Evasion (`ArrowDodgeDetector`):** Uses extracted `c2500.tae` bow release timings (`23000`/`23001` at `1.767s`) and exact `Bullet 25000` kinematics (`v0 = 10 m/s`, `a = 2 m/s^2`) — Stage 1 cleanly drops Sprint & raises a 100%-physical shield before arrival, Stage 2 fires a crisp i-frame roll dead-center through the arrow.
   - Supports **live online PPO fine-tuning** (`--train-live`) directly from real Dark Souls Remastered combat trajectories saved to `data/live_experiences.jsonl`.
6. **Undead Asylum Agent (`DsrAi.Brain`)**:
   - Idempotent 20-phase state machine driven by live event flags + inventory + 3D position — seamlessly resumes from any save state or bonfire death, handles ladders, menus/equipment swapping, boulder trap evasion, Oscar dialogue, balcony plunging attack, and delegates all Hollow & Asylum Demon combat to the trained `NeuralCombatController` (with `--heuristic` fallback available).

---

## Safety Rules

- **Offline mode only.** Set Dark Souls Remastered to Start Offline in Network Settings before running.
- **Read-only memory access** — never modifies game RAM or game files.
- **Focus guard:** Only sends inputs while `DarkSoulsRemastered.exe` is the active foreground window; Alt-Tabbing immediately releases all keys.
- **Instant user override:**
  - `F9`: Pause / Resume AI
  - `F10`: Emergency stop & release all inputs

---

## Quick Start

### 1. Train & Evaluate the PPO Neural Combat Model
```powershell
# Train fresh PPO Actor-Critic combat weights (saves models/combat_policy.json & models/training_log.json)
dotnet run -c Release --project c:\Coding\dsr-ai-player\src\DsrAi.Runner -- --train --iters 200

# Optionally continue training from the saved checkpoint
dotnet run -c Release --project c:\Coding\dsr-ai-player\src\DsrAi.Runner -- --train --resume --iters 120

# Benchmark saved policy across Boss/Hollow arenas + full 60 Hz Undead Asylum simulation
dotnet run -c Release --project c:\Coding\dsr-ai-player\src\DsrAi.Runner -- --eval
```

### 2. Build & Run Unit Tests + 60 Hz Simulation
```powershell
dotnet test c:\Coding\dsr-ai-player\DsrAiPlayer.sln
dotnet run -c Release --project c:\Coding\dsr-ai-player\src\DsrAi.Runner -- --simulate
```

### 3. Probe Live Game Memory (Read-Only Check)
Launch **Dark Souls Remastered** (offline) and load into the Undead Asylum, then verify telemetry:
```powershell
dotnet run -c Release --project c:\Coding\dsr-ai-player\src\DsrAi.Runner -- --probe
```

### 4. Dry-Run (Watch Decisions Live Without Sending Input)
```powershell
dotnet run -c Release --project c:\Coding\dsr-ai-player\src\DsrAi.Runner -- --dry-run
```

### 5. Run Trained Neural AI Live (with Optional Live Online Learning!)
Start a New Game in Undead Asylum (any melee starting class works; automatically equips looted class weapon & shield), wait for the intro cutscene to end inside your cell, then run:
```powershell
# Autonomous play using trained models/combat_policy.json
dotnet run -c Release --project c:\Coding\dsr-ai-player\src\DsrAi.Runner

# Autonomous play + live online PPO fine-tuning from real DSR fights (logs to data/live_experiences.jsonl)
dotnet run -c Release --project c:\Coding\dsr-ai-player\src\DsrAi.Runner -- --train-live
```
Click back into the Dark Souls Remastered window to hand over control. Press `F9` at any time to pause or `F10` to stop.
Add `--heuristic` to run the legacy hand-coded combat state machine instead of the neural network, or `--keys ptde_classic` for classic PTDE bindings (`Q` interact, `E` Estus).

### 6. Save Swapping & Looped Live Practice (`--practice-loop`)
Practice any Undead Asylum checkpoint in a fully automated loop (`Quit Out → Title Screen → Swap DRAKS0005.sl2 → Continue → Play + Live PPO Fine-Tuning → Repeat`), using SpeedSouls-style file swapping on the Title Screen (strictly offline, read-only RAM, automatic immutable backup at `saves/backups/original_DRAKS0005.sl2`, BND4 + SHA-256 verification):
```powershell
# Inspect auto-detected DRAKS0005.sl2, backups, and captured practice saves
dotnet run -c Release --project c:\Coding\dsr-ai-player\src\DsrAi.Runner -- --save-list

# Capture a practice save cleanly from Title Screen (or while DSR is closed)
dotnet run -c Release --project c:\Coding\dsr-ai-player\src\DsrAi.Runner -- --save-capture asylum_cell

# Or while standing at your desired checkpoint in-game, auto-quit, capture, and loop 10 runs!
dotnet run -c Release --project c:\Coding\dsr-ai-player\src\DsrAi.Runner -- --practice-loop --capture-first asylum_cell --episodes 10 --focus

# Loop an already-captured practice save (0 = infinite until F10/Ctrl+C; --stop-on boss for rapid Asylum Demon grinding)
dotnet run -c Release --project c:\Coding\dsr-ai-player\src\DsrAi.Runner -- --practice-loop --save asylum_cell --episodes 0 --stop-on firelink --focus

# Deathless or Hitless practice mode (resets immediately on first death or ANY HP damage!)
dotnet run -c Release --project c:\Coding\dsr-ai-player\src\DsrAi.Runner -- --practice-loop --save asylum_cell --reset-on-death --episodes 20 --focus
dotnet run -c Release --project c:\Coding\dsr-ai-player\src\DsrAi.Runner -- --practice-loop --save asylum_cell --hitless --episodes 0 --focus

# Restore your original DRAKS0005.sl2 backup (when at Title Screen or DSR closed)
dotnet run -c Release --project c:\Coding\dsr-ai-player\src\DsrAi.Runner -- --save-restore
```
Per-episode results (outcome, duration, deaths, arrows dodged, double-chugs, boss HP remaining, online RL updates) are logged to `data/practice_runs.jsonl`.
