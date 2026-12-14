#!/usr/bin/env python3
"""
Dark Souls Remastered Vision-Only Behavioral Cloning Dataset Verifier & PyTorch Loader.

Usage (stdlib only — verifies every JPEG, JSONL record, action balance, and phase split):
    python scripts/vision_dataset.py --dir data/vision_dataset --verify

Usage in a PyTorch training script:
    from scripts.vision_dataset import DsrVisionDataset, CONTINUOUS_KEYS, BINARY_KEYS
    ds = DsrVisionDataset("data/vision_dataset", frame_stack=4, victories_only=True)
    # Each sample yields:
    #   frames: (frame_stack * 3, H, W) float32 tensor in [0, 1]
    #   act_cont: (4,) float32 [move_forward, move_right, camera_dx / 60.0, camera_dy / 60.0]
    #   act_bin:  (19,) float32 binary button targets
    #   aux:      (8,) float32 privileged auxiliary targets (only for training loss; unused at inference!)
"""

from __future__ import annotations

import argparse
import collections
import json
from pathlib import Path
from typing import Any

CONTINUOUS_KEYS = (
    "move_forward",
    "move_right",
    "camera_delta_x",
    "camera_delta_y",
)

BINARY_KEYS = (
    "sprint",
    "block",
    "walk_slow",
    "roll",
    "light_attack",
    "heavy_attack",
    "interact",
    "use_item",
    "lock_on",
    "two_hand",
    "switch_right_weapon",
    "menu_open",
    "menu_left",
    "menu_right",
    "menu_up",
    "menu_down",
    "menu_confirm",
    "menu_cancel",
    "menu_unequip",
)


def verify_dataset(dataset_dir: Path, check_all_jpegs: bool = True) -> dict[str, Any]:
    manifest_path = dataset_dir / "manifest.jsonl"
    if not manifest_path.exists():
        raise FileNotFoundError(f"No manifest.jsonl found in {dataset_dir}")

    episodes = []
    with manifest_path.open("r", encoding="utf-8") as f:
        for line in f:
            line = line.strip()
            if line:
                episodes.append(json.loads(line))

    total_frames = 0
    total_bytes = 0
    missing_frames = 0
    invalid_jpegs = 0
    phase_counts: collections.Counter[str] = collections.Counter()
    action_counts: collections.Counter[str] = collections.Counter()
    combat_frames = 0
    boss_frames = 0
    menu_frames = 0
    arrow_roll_frames = 0
    double_chug_frames = 0
    victories = 0
    hitless = 0

    for ep in episodes:
        ep_dir = dataset_dir / ep["episode_id"]
        if not ep_dir.exists():
            ep_dir = Path(ep["episode_dir"])
        steps_path = ep_dir / "steps.jsonl"
        if not steps_path.exists():
            raise FileNotFoundError(f"Missing steps.jsonl in {ep_dir}")

        if ep.get("victory"):
            victories += 1
        if ep.get("is_hitless"):
            hitless += 1

        with steps_path.open("r", encoding="utf-8") as sf:
            for line in sf:
                line = line.strip()
                if not line:
                    continue
                rec = json.loads(line)
                total_frames += 1

                frame_path = ep_dir / rec["frame_file"]
                if not frame_path.exists():
                    missing_frames += 1
                else:
                    sz = frame_path.stat().st_size
                    total_bytes += sz
                    if check_all_jpegs:
                        with frame_path.open("rb") as jf:
                            hdr = jf.read(3)
                        if hdr != b"\xff\xd8\xff" or sz < 512:
                            invalid_jpegs += 1

                st = rec["state"]
                phase_counts[st["phase"]] += 1
                if st.get("is_combat"):
                    combat_frames += 1
                if st.get("is_boss_fight"):
                    boss_frames += 1
                if st.get("is_menu"):
                    menu_frames += 1

                act = rec["action"]
                for k in BINARY_KEYS:
                    if act.get(k):
                        action_counts[k] += 1

                ev = rec["events"]
                if ev.get("arrow_roll"):
                    arrow_roll_frames += 1
                if ev.get("double_chug"):
                    double_chug_frames += 1

    return {
        "dataset_dir": str(dataset_dir),
        "episodes": len(episodes),
        "victories": victories,
        "hitless": hitless,
        "total_frames": total_frames,
        "total_size_mb": round(total_bytes / (1024 * 1024), 2),
        "avg_jpeg_kb": round((total_bytes / max(1, total_frames)) / 1024, 2),
        "missing_frames": missing_frames,
        "invalid_jpegs": invalid_jpegs,
        "combat_frames": combat_frames,
        "boss_frames": boss_frames,
        "menu_frames": menu_frames,
        "arrow_roll_frames": arrow_roll_frames,
        "double_chug_frames": double_chug_frames,
        "action_counts": dict(action_counts.most_common()),
        "phase_counts": dict(phase_counts.most_common()),
    }


def _build_torch_dataset_class():
    try:
        import torch
        from PIL import Image
        import numpy as np
        from torch.utils.data import Dataset
    except ImportError:
        return None

    class DsrVisionDataset(Dataset):
        """
        PyTorch Dataset for vision-only Dark Souls Remastered Behavioral Cloning.
        Stacks `frame_stack` consecutive RGB frames ending at t -> predicts causally aligned
        expert action a_t + optional privileged auxiliary targets for multi-task representation learning.
        """

        def __init__(
            self,
            dataset_dir: str | Path,
            frame_stack: int = 4,
            victories_only: bool = True,
            combat_only: bool = False,
            exclude_menus: bool = False,
            camera_scale: float = 60.0,
        ):
            self.dataset_dir = Path(dataset_dir)
            self.frame_stack = max(1, frame_stack)
            self.camera_scale = camera_scale
            self.episodes: list[tuple[Path, list[dict[str, Any]]]] = []
            self.index: list[tuple[int, int]] = []
            self.sample_weights: list[float] = []

            manifest_path = self.dataset_dir / "manifest.jsonl"
            with manifest_path.open("r", encoding="utf-8") as mf:
                metas = [json.loads(line) for line in mf if line.strip()]

            for meta in metas:
                if victories_only and not meta.get("victory"):
                    continue
                ep_dir = self.dataset_dir / meta["episode_id"]
                if not ep_dir.exists():
                    ep_dir = Path(meta["episode_dir"])
                steps_path = ep_dir / "steps.jsonl"
                if not steps_path.exists():
                    continue
                with steps_path.open("r", encoding="utf-8") as sf:
                    steps = [json.loads(line) for line in sf if line.strip()]
                if not steps:
                    continue
                ep_idx = len(self.episodes)
                self.episodes.append((ep_dir, steps))

                for i, rec in enumerate(steps):
                    st = rec["state"]
                    act = rec["action"]
                    if combat_only and not st.get("is_combat"):
                        continue
                    if exclude_menus and st.get("is_menu"):
                        continue
                    self.index.append((ep_idx, i))
                    # Higher sampling weight for critical dodge/attack/boss frames
                    w = 1.0
                    if st.get("is_boss_fight"):
                        w *= 3.0
                    elif st.get("is_combat"):
                        w *= 2.0
                    if act.get("roll") or act.get("light_attack") or act.get("heavy_attack") or act.get("use_item"):
                        w *= 2.5
                    self.sample_weights.append(w)

        def __len__(self) -> int:
            return len(self.index)

        def __getitem__(self, idx: int) -> dict[str, Any]:
            ep_idx, step_idx = self.index[idx]
            ep_dir, steps = self.episodes[ep_idx]

            imgs = []
            for offset in range(self.frame_stack - 1, -1, -1):
                src_i = max(0, step_idx - offset)
                p = ep_dir / steps[src_i]["frame_file"]
                arr = np.asarray(Image.open(p).convert("RGB"), dtype=np.float32) / 255.0
                imgs.append(np.transpose(arr, (2, 0, 1)))  # (3, H, W)
            stacked = torch.from_numpy(np.concatenate(imgs, axis=0))

            rec = steps[step_idx]
            act = rec["action"]
            st = rec["state"]

            act_cont = torch.tensor(
                [
                    float(act["move_forward"]),
                    float(act["move_right"]),
                    max(-3.0, min(3.0, float(act["camera_delta_x"]) / self.camera_scale)),
                    max(-3.0, min(3.0, float(act["camera_delta_y"]) / self.camera_scale)),
                ],
                dtype=torch.float32,
            )
            act_bin = torch.tensor([1.0 if act.get(k) else 0.0 for k in BINARY_KEYS], dtype=torch.float32)
            aux = torch.tensor(
                [
                    st["hp"] / max(1.0, float(st["max_hp"])),
                    st["stamina"] / max(1.0, float(st["max_stamina"])),
                    st["estus"] / 5.0,
                    1.0 if st["is_locked_on"] else 0.0,
                    1.0 if st["is_combat"] else 0.0,
                    1.0 if st["is_boss_fight"] else 0.0,
                    st["boss_hp"] / max(1.0, float(st["boss_max_hp"])),
                    max(0.0, min(1.0, (st["nearest_enemy_dist"] if st["nearest_enemy_dist"] >= 0 else 18.0) / 18.0)),
                ],
                dtype=torch.float32,
            )
            return {
                "frames": stacked,
                "act_cont": act_cont,
                "act_bin": act_bin,
                "aux": aux,
            }

    return DsrVisionDataset


DsrVisionDataset = _build_torch_dataset_class()


def main() -> None:
    parser = argparse.ArgumentParser(description="Verify & inspect DSR Vision-Only BC dataset")
    parser.add_argument("--dir", type=Path, default=Path("data/vision_dataset"), help="Dataset root directory")
    parser.add_argument("--verify", action="store_true", help="Verify every JPEG header and JSONL step")
    args = parser.parse_args()

    stats = verify_dataset(args.dir, check_all_jpegs=args.verify)
    print(json.dumps(stats, indent=2))
    if stats["missing_frames"] > 0 or stats["invalid_jpegs"] > 0:
        raise SystemExit(1)


if __name__ == "__main__":
    main()
