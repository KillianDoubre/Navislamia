"""Writes the content the 7.3 client cannot play to Game/Services/client-later-content.json.

Two proofs, both read from the client itself, never guessed:

1. A quest whose title in the client's db_string.rdb carries a "<(version:x.y)>" marker later than 7.3 belongs to a
   later epic (the ten quests of the Cubric Labyrinth, 3600-3609, are marked 7.4). An NPC whose every quest link is
   such a quest stands only for that chain and is excluded with it.
2. An instance dungeon whose start position falls on a map tile the client archive does not hold (no .nfm) cannot be
   drawn (Cubric, instance 30000, on m006_001).

    python tools/export_client_later_content.py <extracted db_*.rdb folder> <client folder holding data.000>

docs/plan-contenu-73.md, lot 2.
"""
import csv
import importlib.util
import json
import pathlib
import re
import struct
import sys

ROOT = pathlib.Path(__file__).resolve().parents[1]
PLAYABLE = 7.3
MAP_LENGTH = 16128


def strings(path):
    data = path.read_bytes()
    count = struct.unpack_from("<I", data, 128)[0]
    offset, result = 132, {}
    for _ in range(count):
        name_len, text_len = struct.unpack_from("<II", data, offset)
        offset += 8 + name_len
        text = data[offset:offset + text_len].split(b"\0")[0].decode("cp1252", "replace")
        offset += text_len
        result[struct.unpack_from("<i", data, offset)[0]] = text
        offset += 24
    return result


def version(text):
    match = re.search(r"version:(\d+\.\d+)", text or "")
    return float(match.group(1)) if match else None


def archive_names(client):
    spec = importlib.util.spec_from_file_location("extract", ROOT / "tools/provision-navislamia/extract_client.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    index = module.xor((client / "data.000").read_bytes())
    names, pos = set(), 0
    while pos < len(index):
        length = index[pos]
        names.add(module.decode(index[pos + 1:pos + 1 + length]).lower())
        pos += length + 9
    return names


def main():
    tables, client = pathlib.Path(sys.argv[1]), pathlib.Path(sys.argv[2])
    texts = strings(tables / "db_string.rdb")
    quest_ids = set()
    with (ROOT / "data/epic7/QuestResource.csv").open(encoding="utf-8-sig") as stream:
        for row in csv.DictReader(stream):
            quest_ids.add(int(row["id"]))
    later_quests = sorted(q for q in quest_ids if (version(texts.get(80000000 + q)) or 0) > PLAYABLE)

    links = {}
    with (ROOT / "data/epic7/QuestLinkResource.csv").open(encoding="utf-8-sig") as stream:
        for row in csv.DictReader(stream):
            links.setdefault(int(row["npc_id"]), set()).add(int(row["quest_id"]))
    later_npcs = sorted(npc for npc, quests in links.items() if quests and quests <= set(later_quests))

    names = archive_names(client)
    dungeons = json.loads((ROOT / "Game/Services/Dungeons/dungeon-resources.json").read_text(encoding="utf-8-sig"))
    later_instances = []
    for instance in dungeons["Instances"]:
        tile = f"m{instance['X'] // MAP_LENGTH:03d}_{instance['Y'] // MAP_LENGTH:03d}.nfm"
        if tile not in names:
            later_instances.append({"Id": instance["Id"], "Tile": tile})

    output = {
        "Source": "7.3 client: quest titles marked version > 7.3 in db_string.rdb, instance tiles absent from data.000",
        "Quests": later_quests,
        "Npcs": later_npcs,
        "Instances": sorted({i["Id"] for i in later_instances}),
        "Evidence": {"InstanceTiles": later_instances},
    }
    target = ROOT / "Game/Services/client-later-content.json"
    target.write_text(json.dumps(output, indent=1) + "\n", encoding="utf-8")
    print(f"{len(later_quests)} quests, {len(later_npcs)} NPCs, {len(output['Instances'])} instances -> {target}")


if __name__ == "__main__":
    main()
