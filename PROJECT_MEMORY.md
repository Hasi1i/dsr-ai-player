# Dark Souls Remastered AI — Project Memory & Roadmap

> **Purpose:** Compact, high-signal handoff document so any fresh session or post-`/compact` turn has full context without re-reading the codebase or re-debugging solved DSR quirks. Update this file whenever a major milestone lands.

## Terminology
- **MRA (Memory-Read Agent):** Our hybrid C# (.NET 10) teacher agent (read-only RAM + extracted navmesh/TAE + PPO neural combat + save-swapper).
- **Vision-Only Student:** The Phase 2 pixel-only agent trained via Behavioral Cloning (BC) + DAgger from MRA recordings, using zero RAM reads at playtime.

---

## 1. Overall Goal & Strategy

Build an autonomous AI that completes **Dark Souls Remastered** (Any% Glitchless — all mandatory bosses, starting cell → Gwyn, Lord of Cinder) in two phases:

1. **Phase 1 (Current Focus) — Full-Game MRA (Memory-Read Agent):**
   Hybrid C# (.NET 10) agent combining read-only RAM telemetry, extracted game navmeshes (`A*`), extracted `TAE` enemy/boss attack timings, a PPO Actor-Critic neural combat network, and automated Title-Screen save-swap practice loops.
2. **Phase 2 (After Phase 1 Completes the Game) — Pixel-Only Vision Student Agent:**
   Use the Phase 1 MRA to record clean RGB gameplay + causally-aligned action datasets (`--record`), train a PyTorch Behavioral Cloning (BC) + DAgger vision-only policy, and run it live at 15 Hz with **zero RAM reads** at playtime.

---

## 2. Hard Constraints & Environment Rules

- **Strictly offline mode** and **strictly read-only memory** (`PROCESS_VM_READ`). Never write game RAM and never modify DSR game install files.
- **Save safety:** Never overwrite `saves/backups/original_DRAKS0005.sl2`. Only swap `DRAKS0005.sl2` when DSR is on the **Title Screen** (`ConnectionStatus.AtMenu`) or closed.
- **Hotkeys & focus:** Respect `F9` (pause/resume) and `F10` (emergency stop); only emit inputs when `DarkSoulsRemastered.exe` is the foreground window.
- **Python on Windows:** Always invoke `py` (Python 3.14), not `python` (Microsoft Store alias).
- **Build & Test (Windows PowerShell 5.1):**
  ```powershell
  Set-Location c:\Coding\dsr-ai-player
  dotnet build src\DsrAi.Runner\DsrAi.Runner.csproj -c Release --no-restore -m:1 /nr:false /p:UseSharedCompilation=false
  ```
  *(In sandboxed turns where user profile dirs are restricted, redirect `DOTNET_CLI_HOME`, `APPDATA`, `LOCALAPPDATA`, and `NUGET_PACKAGES` to a writable scratch dir before building/testing.)*

---

## 3. What We Have Completed (Milestone 1: Undead Asylum — DONE & VERIFIED)

The memory-read agent reliably beats **Northern Undead Asylum** autonomously from the starting cell through defeating the **Asylum Demon** and getting carried to **Firelink Shrine**.

### Verified Status Snapshot
- **Build & Tests:** `0` warnings, `0` errors; **`41/41` xUnit tests passing** (`tests/DsrAi.Tests/`).
- **MILESTONE ACHIEVED — Verified 0-Hit (Hitless) Cell → Firelink Shrine Run (First Try!):**
  - **`HITLESS_VICTORY_CROW_CUTSCENE` in `235.6s`** (3 min 55s) | **`Hits = 0 (-0 HP)`** | **`Deaths = 0`** | **`Estus = 5/5` unused** | **`10` arrows dodged** | **`11.4s` Asylum Demon kill (`616/616 HP`)** — achieved on **Episode 1/1** with `--hitless --stop-on-hitless --no-train-live`!
  - **Key hitless upgrades that nailed it:**
    1. **Post-arrow `LootShield`** (`WaitPostArrow` `+0.50s` post-roll safe pickup window + `bypassArrowWait` so Spider Shield `1462000` always equips cleanly with `0` arrow hits).
    2. **Point-blank archer `1.767s` release guard** (`ArrowDodgeDetector` down to `0.3m` + `IsHollowMeleeThreat` holding shield across `[1.10s..2.15s]` for stripped archer `3000/3001`).
    3. **F2 Corner-Leash 1v1** (`(-7.80, 208.55, -29.80)` behind the solid stone corner wall — breaks `1810104`'s line-of-sight and separates the two melee Hollows into staggered 1v1s).
    4. **1-Shot `R2` (`TapHeavyAttack`) vs Hollows + No-Roll-After-Block (1v1)** — one-shots `69 HP` Hollows cleanly with a vertical chop (no `5–12 HP` hyper-armor trades, no wall bounces, no wasted stamina rolls after shield rebounds).
    5. **2H Balcony Plunge / Jump-Plunge (`AnimId=1550` free-fall guard + `0.35s` post-2H settle)** — `0` fall damage, `417–545` plunge dmg + `93%` sim-hitless PPO boss policy.
  - **Retrained PPO policy (`models/combat_policy.json`):** `100%` sim Boss WR (**`93%` sim hitless** under authentic `0.40s` lingering-hitbox physics + `0.433s` Fast Roll i-frames), `96.7%` Hollow 1v1 (`95%` hitless), `100%` Hollow 2v1, `22%` Hollow shield usage.
  - **Prior 20-run Vision Dataset (`data/vision_dataset/`):** **17 verified victory runs** (`59,054` RGB JPEGs, `320x180 @ 15 FPS`, `1.15 GB`, `0` corrupt / `0` dropped / `0` jump frames).
- **Current DSR Save State:** Reset cleanly to `saves/asylum_cell.sl2` (`Pos=(-15.58, 184.74, -46.89)`, `HP=616/616`, `Estus=0`, `BossDead=False`, `Firelink=False`, `sha256=0bd49bc9a43b`). Original save safely preserved at `saves/backups/original_DRAKS0005.sl2`.

### Codebase Architecture (`c:\Coding\dsr-ai-player`)
| Component | Key Files | Role |
| :--- | :--- | :--- |
| **Core & Data** | `src/DsrAi.Core/` (`AsylumConstants.cs`, `GameSnapshot.cs`, `NavMesh.cs`, `NavPathfinder.cs`, `AttackDatabase.cs`, `SaveSwapManager.cs`) | World state snapshots, A* navmesh pathfinding (`2,706` Asylum tris), extracted `TAE` attack timings, safe `DRAKS0005.sl2` save swapping + SHA-256 verification. |
| **Memory Reader** | `src/DsrAi.Memory/` (`DsrOffsets.cs`, `DsrMemoryReader.cs`, `NativeMemory.cs`) | Read-only AOB-scanned DSR 1.3.1.0 telemetry: player pos/yaw/HP/stamina/anim/weapons/armor/inventory, camera matrix, lock-on state, event flags, enemies, arrows/bullets. |
| **Input & Camera** | `src/DsrAi.Input/` (`SendInputController.cs`, `CameraSteerer.cs`, `KeyBindingProfile.cs`) | Win32 `SendInput` keyboard/mouse driver, mouse-look PID + anti-stuck + stamina hysteresis + anti-jump cooldown. |
| **RL Combat** | `src/DsrAi.RL/` (`ActorCriticNetwork.cs`, `CombatFeatureExtractor.cs`, `CombatTrainingEnv.cs`, `PpoTrainer.cs`, `NeuralCombatController.cs`), `models/combat_policy.json` | `24,875`-param PPO Actor-Critic MLP trained in headless 60 Hz TAE sim (`100%` sim Boss WR / `73%` hitless, `100%` Hollow 1v1, `93%` Hollow 2v1) + optional live online fine-tuning. |
| **Brain & Recorder** | `src/DsrAi.Brain/` (`AsylumAgent.cs`, `AsylumGoal.cs`, `AsylumDemonBossAI.cs`, `ArrowDodgeDetector.cs`, `TitleScreenAutomator.cs`, `GdiScreenCapturer.cs`, `VisionRecorder.cs`) | Asylum progression state machine, armor strip for `< 25%` Fast Roll, weapon/shield equipper, plunging attack + Estus double-chug (`<= 90%` HP rule) + greedy 1-hit finisher, arrow rolling, Title-Screen quit/swap/load automation, zero-dependency 15 Hz GDI+ vision dataset recorder. |
| **Runner & Scripts** | `src/DsrAi.Runner/` (`Program.cs`, `PracticeLoopRunner.cs`), `tools/extract_asylum_data.py`, `scripts/vision_dataset.py` | CLI entry point, automated multi-episode practice harness, Asylum game-asset extractor, Python dataset verifier & PyTorch `DsrVisionDataset` loader. |

### Solved DSR 1.3.1.0 Quirks (Do Not Re-Debug!)
1. **Live-verified `PlayerGameData` offsets** (`GameDataMan -> +0x10`):
   `+0x308` Stance, `+0x324` LH1, `+0x328` RH1, `+0x344` Head, `+0x348` Chest, `+0x34C` Hands, `+0x350` Legs. Bare-skin armor IDs: `900000` (Head), `901000` (Chest), `902000` (Hands), `903000` (Legs).
2. **Equipment Menu Layout:**
   Overview grid: `Row 0: [RH1, RH2]`, `Row 1: [LH1, LH2]`, `Row 2: [Head, Chest, Hands, Legs]`.
   Pressing **`F`** (`0x46`, `TapMenuUnequip`) immediately unequips any highlighted slot. Weapon/Shield picker has `Row 0 = [Empty 900000]` followed by inventory sorted by category/ID.
3. **DS1 `Space` Key Physics:**
   - **Roll triggers on release**, so holding `Space` (sprint) on the next tick swallows a roll → solved via `40ms` roll pulse + `180ms` `_postRollSprintSuppressTimer`.
   - **Releasing sprint and tapping `Space` within ~280ms triggers an accidental Jump** (`Anim 740/741`) → solved via `CameraSteerer` Schmitt-trigger stamina hysteresis (`stop <= 22`, `resume >= 62%` + `0.55s` cooldown) + `SendInputController` `450ms` sprint re-engage cooldown (`jump_frames = 0`).
4. **Combat & Navigation Lessons:**
   - Always freeze PPO weights (`--no-train-live`) during dataset recording so stochastic exploration doesn't cause avoidable deaths or weight drift.
   - Reset `CameraSteerer._mousePolarity = 1f` on every episode reset so a stray user mouse bump can't invert steering across runs.
   - Arrows (`Bullet 25000`, `v0=10 m/s, a=2 m/s²`): Stage 1 (`<= 0.72s`) drops sprint + blocks, Stage 2 (`<= 0.30s`) fast-rolls.
   - 2v1 narrow corridors: engage early (`4.5m`) and backpedal-block (`MoveForward = -0.55f, Block = true`) to funnel enemies rather than getting flanked naked.

### Asylum Hit Audit & Hitless Upgrade Notes (From 17 Recorded Runs, 167 Hits Total)
- **Where hits happened:** `TraverseBossFogGate` (F2 2v1 Hollows `1810110`/`1810111`: **56.3%**, `5.53/run`), `FightAsylumDemon` (**31.7%**, `3.12/run` — **74%** from 3 lingering `0.37–0.40s` moves `3005`, `3006`, `3008` that outlast Fast Roll's `0.433s` i-frames), `TraverseHallwayFog` (corridor archer `1810112` melee swipe: **9.0%**), `LootClassWeapon` (arrow: **3.0%**). Every other phase had **0 hits**.
- **Target MRA quality for BC data:** **~85% hitless + ~15% 0-death recovery wins** (high-skill dominant habits + real Estus/recovery examples, **no deaths** in recorded BC data).
- **Planned Asylum MRA upgrades (if/when polishing Asylum):**
  1. Strict 100%-physical shield-rebound + 1v1 pull in F2 corridor (`TraverseBossFogGate`) & shield-up approach on `1810112`.
  2. Space radially OUT of Asylum Demon `3005`/`3006`/`3008` instead of rolling into lingering hitboxes + hitless-weighted PPO retrain.
  3. **2H Jump-Plunge tech:** Two-hand (`Y`) on the boss balcony and trigger simultaneous **`Forward + HeavyAttack (R2)`** off the ledge to proc **both** the jumping attack AND plunging attack damage on Asylum Demon!
  4. Arrow-safe `LootWeapon:Nav` + fix the rare `WalkToCrowCliff`/`OpenExitDoors` timeout stalls.

---

## 4. Useful CLI Commands

```powershell
# Probe live DSR memory (read-only)
.\src\DsrAi.Runner\bin\Release\net10.0\DsrAi.Runner.exe --probe

# Safely reset live DSR to starting-cell practice save (quits to Title -> swaps -> reloads)
.\src\DsrAi.Runner\bin\Release\net10.0\DsrAi.Runner.exe --save-reset asylum_cell --focus

# List / capture / restore saves
.\src\DsrAi.Runner\bin\Release\net10.0\DsrAi.Runner.exe --save-list
.\src\DsrAi.Runner\bin\Release\net10.0\DsrAi.Runner.exe --save-capture <checkpoint_name>
.\src\DsrAi.Runner\bin\Release\net10.0\DsrAi.Runner.exe --save-restore

# Automated practice loop + vision dataset recording (frozen teacher, keep victories only)
.\src\DsrAi.Runner\bin\Release\net10.0\DsrAi.Runner.exe --practice-loop --save asylum_cell --episodes 20 --no-train-live --record --record-victories-only --focus

# Offline PPO training & evaluation
.\src\DsrAi.Runner\bin\Release\net10.0\DsrAi.Runner.exe --train --iters 160
.\src\DsrAi.Runner\bin\Release\net10.0\DsrAi.Runner.exe --eval

# Verify recorded vision dataset integrity
py scripts\vision_dataset.py --dir data\vision_dataset --verify
```

---

## 5. Roadmap — What We Want To Do Next

### Phase 1: Full-Game Any% Glitchless Memory-Read Agent (Next Priority)

#### Step 1.1 — Lock In Route & Late-Game Build Plan
Decide before writing code:
- **Starting Gift / Route:** Check whether the active save has **Master Key** (skips Taurus, Capra, Depths, Gaping Dragon, Upper Blighttown) or not — and decide if we stay on the current Bandit save or start a dedicated optimized character (e.g., Bandit/Warrior/Pyromancer + Master Key).
- **Weapon & Upgrade Path (Late-Game Scaling):**
  - **Great Scythe** (early Catacombs pickup + **Pinwheel / Rite of Kindling for 20 Estus** right after Firelink): amazing reach, bleed, `A` DEX scaling — needs **Large Ember** (Depths) + **Very Large Ember** (New Londo) for `+15`, OR **Fire/Chaos** at Vamos (Catacombs) for low-stat scaling.
  - **Alternative / Backup comparison:** Twinkling Titanite weapons (e.g., **Black Knight Halberd** if dropped, **Gravelord Sword**) or **Zweihander** (`+10/+15` or Lightning) + **Havel's Armor** for poise-tanking Four Kings / Nito.
- **Required Bosses (~13–15 depending on Master Key & Chaos shortcut):**
  `Asylum Demon` *(done)* → `Bell Gargoyles` → `Quelaag` → `Iron Golem` → `Ornstein & Smough` → `Pinwheel` → `Nito` → `Sif` → `Four Kings` → `Seath` → `Ceaseless Discharge` → `Demon Firesage` → `Centipede Demon` → `Bed of Chaos` → `Gwyn`.

#### Step 1.2 — Generalize Core Engine From Single-Map Asylum → Full Lordran
- Generalize `tools/extract_asylum_data.py` into a **multi-map extractor** (`m10`–`m18`: navmeshes, MSB landmarks/doors/elevators/bonfires, TAE enemy/boss attack databases, event flag maps).
- Add **multi-map state & world graph** in `DsrAi.Core` + `DsrAi.Memory` (current map/area ID, bonfire warp menu, level-up menu, blacksmith upgrade/repair menu, ring-swap automation for **Covenant of Artorias** & **Orange Charred Ring**).
- Add **non-navmesh traversal primitives**:
  - Elevators & waiting for platforms (Parish↔Firelink, Blighttown waterwheel, Anor Londo lift, Duke's elevators, New Londo lift).
  - Timed hazards & narrow walkways (Sen's Fortress pendulums/boulders, Anor Londo rafters & Silver Knight archers, Crystal Cave invisible paths, Catacombs bridge jump).
  - Scripted transitions (Iron Golem ring cutscene, Seath mandatory death + cell escape, Lordvessel placement & warping).

#### Step 1.3 — Scale Combat Simulator & PPO Policy
- Upgrade `CombatFeatureExtractor` + `ActorCriticNetwork` (e.g., ~100k–250k params) to support:
  - Multi-boss / duo awareness (**Ornstein & Smough**, **Bell Gargoyles**, **Four Kings**).
  - AoE / lava / breath / homing projectile / curse-meter awareness (**Quelaag**, **Nito**, **Seath**, **Four Kings**).
  - Boss-specific scripted/hybrid mechanics where needed (**Bed of Chaos** platforming/orb sequence, **Seath** primordial crystal break, **Gwyn** aggressive roll/parry).

#### Step 1.4 — Zone-by-Zone Build & `--practice-loop` Checkpointing
Build and live-verify one leg at a time, capturing a `.sl2` checkpoint at the start of every zone and outside every boss fog gate:
1. `Firelink → Catacombs` (Great Scythe + Pinwheel / Rite of Kindling)
2. `Firelink → Undead Parish → Bell Gargoyles` (+ weapon upgrade at Andre)
3. `Blighttown → Quelaag` (Bell #2)
4. `Sen's Fortress → Iron Golem`
5. `Anor Londo → Ornstein & Smough` (Lordvessel)
6. `Darkroot Garden → Sif` & `New Londo → Four Kings`
7. `Tomb of the Giants → Gravelord Nito`
8. `Duke's Archives + Crystal Cave → Seath the Scaleless`
9. `Demon Ruins + Lost Izalith → Ceaseless / Firesage / Centipede / Bed of Chaos`
10. `Kiln of the First Flame → Gwyn, Lord of Cinder`
11. **Full continuous Cell → Gwyn end-to-end verification run!**

---

### Phase 2: Pixel-Only Vision Student Agent (After Phase 1 Succeeds)
1. Record clean, frozen-teacher (`--no-train-live --record`) demonstrations across Asylum + full-game segments (already have **17 Asylum runs** ready in `data/vision_dataset/`).
2. Train a PyTorch Behavioral Cloning (BC) vision policy (`scripts/train_vision_bc.py`) using `DsrVisionDataset` (4-frame RGB stack `(12, 180, 320)`, pretrained CNN/ConvNeXt encoder + optional temporal GRU, continuous + pos-weighted binary action heads + training-only privileged aux heads, episode-level train/val split).
3. Build a **15 Hz live Vision-Only inference runner** (ONNX in C# `DsrAi.Runner --vision-play` or Python runner) that uses **only screen pixels** (`GdiScreenCapturer` + `SendInputController`, zero RAM reads).
4. Run **DAgger** iterations (vision student plays live while memory-read teacher silently records corrective labels on recovery states) to eliminate covariate shift.
