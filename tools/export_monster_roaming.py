"""Writes DevConsole/monster-roaming.73.json: the patrols of the world (StructRoamer) and the monsters that walk alone.

    python tools/export_monster_roaming.py --lua "<Epic 7 Part 4>/trunk/monster_roaming.lua" --client-dir artifacts/client73

Sources: RoamingResource and RoamingPointResource (data/epic7, tools/rdu.py) and the respawn_roaming_mob calls of the
Lua: respawn_roaming_mob( roaming_id, monster_id, angle, distance in metres, respawn interval in seconds )
(ScriptMonster.cpp: distance x 12, interval x 100). A monster the 7.3 client does not know is left out.

The older system of the same script, one monster per call: respawn_rare_mob( -1, respawn interval in ticks, x, y,
monster_id, 1, wanders, way_point_id ), add_way_point and set_way_point_type( way_point_id, 1 there and back | 2 round )
(ScriptNPC.cpp SCRIPT_AddRareMobRespawnInfo). Without a way_point_id the monster stands where it is.
"""
import argparse
import collections
import csv
import json
import math
import pathlib
import re

import client73_ids
from lua_functions import read_source

UNIT = 12
SPEED_BYTE = 7  # onRoamingInfo (RoamingLoader.cpp:56): move_speed / 7, the byte of TS_SC_MOVE
MAP = 16128

# The points of a patrol follow each other within a few hundred units; the longest true leg measures 4 011. A dozen routes
# hold a mistyped point (1202142 starts at x = 20260 among 202xxx): the official server walks the patrol there, 182 000
# units away and through every wall. Such a point is left out.
LONGEST_LEG = 5000

# Two points on each side of the gap: the y of the first two (14 367) belongs to no patrol of the 1202xxx dungeon, whose
# others stand between 22 752 and 48 067.
WRONG_POINTS = {1202117: (0, 1)}


def lua_calls(path, name):
    text = read_source(path)
    for arguments in re.findall(name + r"\s*\(([^)]*)\)", text):
        yield [int(value) for value in arguments.split(",")]


def rows(directory, table):
    with open(pathlib.Path(directory) / f"{table}.csv", encoding="utf-8", newline="") as file:
        yield from csv.DictReader(file)


def without_typos(points):
    """The largest run of points that hold together, in their order."""
    groups = []
    for point in points:
        near = [g for g in groups if any(math.dist(point, other) <= LONGEST_LEG for other in g)]
        merged = [point] + [p for g in near for p in g]
        groups = [g for g in groups if g not in near] + [merged]
    best = max(groups, key=len)
    if sum(len(g) == len(best) for g in groups) > 1:
        raise ValueError(f"no majority among {points}")
    return [point for point in points if point in best]


def lone_walkers(lua, known):
    routes, kinds = collections.defaultdict(list), {}
    for route, x, y in lua_calls(lua, "add_way_point"):
        routes[route].append({"X": x, "Y": y})
    for route, kind in lua_calls(lua, "set_way_point_type"):
        kinds[route] = kind

    walkers = []
    for _, interval, x, y, monster, count, _, *route in lua_calls(lua, "respawn_rare_mob"):
        route = route[0] if route else 0
        if monster not in known:
            continue
        if count != 1 or (route and (len(routes[route]) < 2 or route not in kinds)):
            raise ValueError(f"unexpected respawn_rare_mob of {monster} on route {route}")
        walkers.append({"Id": route, "MonsterId": monster, "X": x, "Y": y, "RespawnTicks": interval,
                        "Round": kinds.get(route) == 2, "Points": routes[route] if route else []})
    return walkers


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--lua", required=True)
    parser.add_argument("--source", default="data/epic7")
    parser.add_argument("--client-dir", default="artifacts/client73")
    parser.add_argument("--output", default="DevConsole/monster-roaming.73.json")
    options = parser.parse_args()

    known = client73_ids.monster_ids(options.client_dir)
    points = collections.defaultdict(list)
    for row in rows(options.source, "RoamingPointResource"):
        points[int(row["roaming_id"])].append((int(row["point_id"]), float(row["x"]), float(row["y"])))

    members, unknown = collections.defaultdict(list), set()
    for roaming, monster, angle, distance, interval in lua_calls(options.lua, "respawn_roaming_mob"):
        if monster not in known:
            unknown.add(monster)
            continue
        members[roaming].append({"MonsterId": monster, "Angle": angle, "Distance": distance * UNIT,
                                 "RespawnTicks": interval * 100})

    groups, corrected, tests = [], [], []
    for row in sorted(rows(options.source, "RoamingResource"), key=lambda r: int(r["id"])):
        roaming = int(row["id"])
        if roaming not in members or not points[roaming]:
            continue
        route = [(x, y) for index, x, y in sorted(points[roaming]) if index not in WRONG_POINTS.get(roaming, ())]
        kept = without_typos(route)
        if len(kept) != len(points[roaming]):
            corrected.append(roaming)
        if all(x < MAP and y < MAP for x, y in kept):
            tests.append(roaming)  # the empty first tile of the map, where the developers tried it out
            continue
        groups.append({
            "Id": roaming, "Round": row["roaming_type"] == "0", "Speed": int(row["move_speed"]) // SPEED_BYTE,
            "HateType": int(row["hate_type"]), "RespawnTicks": int(row["respawn_interval"]),
            "HealsOnReturn": int(row["special_ability"]) & 1 == 1,
            "Points": [{"X": x, "Y": y} for x, y in kept], "Members": members[roaming]})

    walkers = lone_walkers(options.lua, known)

    left_out = sorted(set(members) - {group["Id"] for group in groups} - set(tests))
    catalog = {
        "Metadata": {
            "ClientEpic": "7.3",
            "Source": "Epic 7 RoamingResource, RoamingPointResource and monster_roaming.lua, filtered by the client db_monster.rdb",
            "WalkerCount": sum(1 for w in walkers if w["Points"]), "StandingCount": sum(1 for w in walkers if not w["Points"]),
            "GroupCount": len(groups), "MonsterCount": sum(len(group["Members"]) for group in groups),
            "RoutesWithoutAMistypedPoint": corrected, "TestGroups": tests, "GroupsWithoutResource": left_out,
            "UnknownMonsters": sorted(unknown)},
        "MonsterRoamingCatalog": {"Groups": groups, "Walkers": walkers}}
    with open(options.output, "w", encoding="utf-8", newline="\n") as file:
        json.dump(catalog, file, separators=(",", ":"))
    print(json.dumps(catalog["Metadata"], indent=1))


if __name__ == "__main__":
    main()
