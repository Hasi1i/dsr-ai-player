"""Extract Undead Asylum (m18_01_00_00) navmesh, MSB landmarks, and TAE attack timings
directly from a local Dark Souls Remastered Steam installation (read-only).

Outputs:
  data/asylum_navmesh.json    - Stitched 20-tile world-space navmesh (2,706 triangles)
  data/asylum_landmarks.json  - Exact MSB world positions, regions, doors, bonfires, flags
  data/attack_timings.json    - Exact TAE hitbox windows for Asylum Demon (c2232) & Hollows (c2500)
"""

from __future__ import annotations

import argparse
from collections import defaultdict
import json
import os
from pathlib import Path
import struct
import sys
import tempfile

# Keep soulstruct config self-contained if running without user AppData access
if not os.environ.get("SOULSTRUCT_ALLOW_REAL_HOME"):
    _tmp_home = Path(tempfile.gettempdir()) / "dsr_ai_soulstruct_home"
    _tmp_home.mkdir(parents=True, exist_ok=True)
    os.environ["USERPROFILE"] = str(_tmp_home)

from soulstruct.base.maps.navmesh.nvm import NavmeshFlag
from soulstruct.containers import Binder
from soulstruct.darksouls1r.maps.msb import MSB
from soulstruct.darksouls1r.maps.navmesh.nvmbnd import NVMBND

DEFAULT_DSR_DIR = Path(r"C:\Program Files (x86)\Steam\steamapps\common\DARK SOULS REMASTERED")


def extract_navmesh(dsr_dir: Path, msb: MSB) -> dict:
    # Build per-navmesh world offset lookup from MSB (all Undead Asylum tiles are Y += 200)
    tile_offsets: dict[str, tuple[float, float, float]] = {}
    for nm in msb.navmeshes:
        if nm.model is not None:
            tile_offsets[nm.model.name] = (
                float(nm.translate.x),
                float(nm.translate.y),
                float(nm.translate.z),
            )

    nvmbnd = NVMBND.from_path(dsr_dir / "map/m18_01_00_00/m18_01_00_00.nvmbnd.dcx")

    vertices: list[list[float]] = []
    triangles: list[dict] = []

    for entry_name in nvmbnd.get_entry_names():
        stem = entry_name.split(".")[0]  # e.g., n0000B1A18
        model_key = stem[:-3] if stem.endswith("A18") else stem  # e.g., n0000B1
        ox, oy, oz = tile_offsets.get(model_key, (0.0, 200.0, 0.0))

        nvm = nvmbnd.get_nvm(stem)
        v_base = len(vertices)
        t_base = len(triangles)

        for v in nvm.vertices:
            vertices.append([
                round(float(v[0]) + ox, 4),
                round(float(v[1]) + oy, 4),
                round(float(v[2]) + oz, 4),
            ])

        for i, tri in enumerate(nvm.triangles):
            i0, i1, i2 = (v_base + int(idx) for idx in tri.vertex_indices)
            p0, p1, p2 = vertices[i0], vertices[i1], vertices[i2]
            cx = round((p0[0] + p1[0] + p2[0]) / 3.0, 4)
            cy = round((p0[1] + p1[1] + p2[1]) / 3.0, 4)
            cz = round((p0[2] + p1[2] + p2[2]) / 3.0, 4)
            nbrs = sorted({t_base + int(ci) for ci in tri.connected_indices if int(ci) >= 0})
            triangles.append({
                "id": t_base + i,
                "tile": stem,
                "v": [i0, i1, i2],
                "c": [cx, cy, cz],
                "flags": int(tri.flags),
                "nbrs": nbrs,
            })

    # Stitch adjacent NVM tiles by matching shared boundary edges within 0.25m
    def quant(p: list[float], eps: float = 0.25) -> tuple[int, int, int]:
        return (round(p[0] / eps), round(p[1] / eps), round(p[2] / eps))

    vert_to_tris: dict[tuple[int, int, int], set[int]] = defaultdict(set)
    for t in triangles:
        for vi in t["v"]:
            qx, qy, qz = quant(vertices[vi])
            for dx in (-1, 0, 1):
                for dy in (-1, 0, 1):
                    for dz in (-1, 0, 1):
                        vert_to_tris[(qx + dx, qy + dy, qz + dz)].add(t["id"])

    nbr_sets = [set(t["nbrs"]) for t in triangles]
    cross_links = 0
    for t in triangles:
        tid = t["id"]
        pts = [vertices[vi] for vi in t["v"]]
        for a, b in ((pts[0], pts[1]), (pts[1], pts[2]), (pts[2], pts[0])):
            cands = vert_to_tris[quant(a)] & vert_to_tris[quant(b)]
            for cid in cands:
                if cid <= tid or triangles[cid]["tile"] == t["tile"]:
                    continue
                other_pts = [vertices[vi] for vi in triangles[cid]["v"]]

                def near_any(pt: list[float], vs: list[list[float]]) -> bool:
                    return any(
                        (pt[0] - u[0]) ** 2 + (pt[1] - u[1]) ** 2 + (pt[2] - u[2]) ** 2 <= 0.25 ** 2
                        for u in vs
                    )

                if near_any(a, other_pts) and near_any(b, other_pts):
                    if cid not in nbr_sets[tid]:
                        nbr_sets[tid].add(cid)
                        nbr_sets[cid].add(tid)
                        cross_links += 1

    for i, t in enumerate(triangles):
        t["nbrs"] = sorted(nbr_sets[i])

    return {
        "mapId": "m18_01_00_00",
        "vertexCount": len(vertices),
        "triangleCount": len(triangles),
        "crossTileLinks": cross_links,
        "flagBits": {
            "wall": int(NavmeshFlag.Wall.value),
            "hole": int(NavmeshFlag.Hole.value),
            "disable": int(NavmeshFlag.Disable.value),
            "ladder": int(NavmeshFlag.Ladder.value),
            "door": int(NavmeshFlag.Door.value),
            "exit": int(NavmeshFlag.Exit.value),
            "degenerate": int(NavmeshFlag.Degenerate.value),
        },
        "vertices": vertices,
        "triangles": triangles,
    }


def extract_landmarks(msb: MSB) -> dict:
    def vec(v) -> list[float]:
        return [round(float(v.x), 3), round(float(v.y), 3), round(float(v.z), 3)]

    objects = {}
    for o in msb.objects:
        if o.entity_id > 0:
            objects[str(o.entity_id)] = {
                "entityId": int(o.entity_id),
                "name": o.name,
                "model": o.model.name if o.model else "",
                "pos": vec(o.translate),
                "rotY": round(float(o.rotate.y), 2),
            }

    characters = {}
    for c in msb.characters:
        if c.entity_id > 0:
            characters[str(c.entity_id)] = {
                "entityId": int(c.entity_id),
                "name": c.name,
                "model": c.model.name if c.model else "",
                "characterId": int(c.character_id),
                "aiId": int(c.ai_id),
                "pos": vec(c.translate),
                "rotY": round(float(c.rotate.y), 2),
            }

    regions = {}
    for r in msb.regions:
        if r.entity_id > 0:
            entry = {
                "entityId": int(r.entity_id),
                "name": r.name,
                "shape": type(r.shape).__name__,
                "pos": vec(r.translate),
                "rotY": round(float(r.rotate.y), 2),
            }
            if hasattr(r.shape, "width"):
                entry["width"] = round(float(r.shape.width), 3)
                entry["height"] = round(float(r.shape.height), 3)
                entry["depth"] = round(float(r.shape.depth), 3)
            elif hasattr(r.shape, "radius"):
                entry["radius"] = round(float(r.shape.radius), 3)
                entry["height"] = round(float(getattr(r.shape, "height", 0.0)), 3)
            regions[str(r.entity_id)] = entry

    return {
        "mapId": "m18_01_00_00",
        "objects": objects,
        "characters": characters,
        "regions": regions,
    }


def parse_chr_tae(anibnd_path: Path, model_name: str, anim_ranges: tuple[tuple[int, int], ...] = ((3000, 3030),)) -> dict:
    binder = Binder.from_path(anibnd_path)
    tae = next(e.data for e in binder.entries if e.name.lower().endswith(".tae"))
    anim_count, anim_ids_off = struct.unpack_from("<II", tae, 0x54)

    attacks: dict[str, dict] = {}
    for i in range(anim_count):
        aid, doff = struct.unpack_from("<II", tae, anim_ids_off + i * 8)
        if not any(lo <= aid <= hi for lo, hi in anim_ranges):
            continue
        ec, eo, _, _, _, _, _ = struct.unpack_from("<7I", tae, doff)
        hitboxes = []
        has_projectile = False
        max_t = 0.0
        for j in range(ec):
            st_off, et_off, ed_off = struct.unpack_from("<3I", tae, eo + j * 12)
            st = float(struct.unpack_from("<f", tae, st_off)[0])
            et = float(struct.unpack_from("<f", tae, et_off)[0])
            etype, p_off = struct.unpack_from("<II", tae, ed_off)
            if et > max_t:
                max_t = et
            if etype == 1:  # InvokeAttackBehavior
                _, _, behav_id = struct.unpack_from("<III", tae, p_off)
                hitboxes.append({
                    "start": round(st, 3),
                    "end": round(et, 3),
                    "behaviorId": int(behav_id),
                })
            elif etype == 2:  # Bullet / shockwave / arrow projectile
                if model_name == "c2500":
                    has_projectile = True
                hitboxes.append({
                    "start": round(st, 3),
                    "end": round(et, 3),
                    "behaviorId": -1,
                })
        if hitboxes:
            hitboxes.sort(key=lambda h: h["start"])
            attacks[str(aid)] = {
                "animId": int(aid),
                "duration": round(max_t, 3),
                "firstHitStart": hitboxes[0]["start"],
                "lastHitEnd": max(h["end"] for h in hitboxes),
                "isAoeOrJump": aid in (3008, 3009, 3014, 3023) if model_name == "c2232" else False,
                "isMultiHit": len(hitboxes) >= 3,
                "isProjectile": has_projectile,
                "hitboxes": hitboxes,
            }
    return attacks


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dsr", type=Path, default=DEFAULT_DSR_DIR)
    parser.add_argument("--out", type=Path, default=Path(__file__).resolve().parent.parent / "data")
    args = parser.parse_args()

    if not (args.dsr / "map/MapStudio/m18_01_00_00.msb").exists():
        print(f"Could not find DSR map files under {args.dsr}", file=sys.stderr)
        return 1

    args.out.mkdir(parents=True, exist_ok=True)
    msb = MSB.from_path(args.dsr / "map/MapStudio/m18_01_00_00.msb")

    navmesh = extract_navmesh(args.dsr, msb)
    (args.out / "asylum_navmesh.json").write_text(json.dumps(navmesh, separators=(",", ":")), encoding="utf-8")
    print(f"Wrote asylum_navmesh.json: {navmesh['vertexCount']} verts, {navmesh['triangleCount']} tris, {navmesh['crossTileLinks']} stitched links")

    landmarks = extract_landmarks(msb)
    (args.out / "asylum_landmarks.json").write_text(json.dumps(landmarks, indent=2, ensure_ascii=False), encoding="utf-8")
    print(f"Wrote asylum_landmarks.json: {len(landmarks['objects'])} objects, {len(landmarks['characters'])} characters, {len(landmarks['regions'])} regions")

    timings = {
        "c2232": parse_chr_tae(args.dsr / "chr/c2232.anibnd.dcx", "c2232", ((3000, 3030),)),
        "c2500": parse_chr_tae(args.dsr / "chr/c2500.anibnd.dcx", "c2500", ((3000, 3030), (13000, 13030), (23000, 23030))),
    }
    (args.out / "attack_timings.json").write_text(json.dumps(timings, indent=2), encoding="utf-8")
    print(f"Wrote attack_timings.json: c2232={len(timings['c2232'])} attacks, c2500={len(timings['c2500'])} attacks")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
