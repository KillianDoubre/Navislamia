"""Audits the "<(version:x.y)>" markers of the 7.3 client's strings against what a player can reach on the server.

The client's db_string.rdb is a late rebuild: a marker dates the text, not always the content. For each resource
whose client text is marked later than 7.3, this reports whether a player can reach it on this server, from the
catalogues the server loads (skill trees, creature trees, item use, markets, drops, item shop, spawns, quests) and the
Epic 7 tables (data/epic7).

    python tools/audit_client_versions.py <extracted db_*.rdb folder> [report.md]
"""
import csv
import json
import pathlib
import re
import struct
import sys

ROOT = pathlib.Path(__file__).resolve().parents[1]
PLAYABLE = 7.3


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


def rows(name):
    with (ROOT / "data/epic7" / f"{name}.csv").open(encoding="utf-8-sig") as stream:
        return list(csv.DictReader(stream))


def numbers(path):
    text = (ROOT / path).read_text(encoding="utf-8-sig")
    return {int(n) for n in re.findall(r"(?<![\d.])\d{3,10}(?![\d.])", text)}


def as_int(value):
    try:
        return int(float(value))
    except (TypeError, ValueError):
        return 0


def main():
    texts = strings(pathlib.Path(sys.argv[1]) / "db_string.rdb")

    def later(code):
        match = re.search(r"version:(\d+\.\d+)", texts.get(as_int(code), ""))
        return float(match.group(1)) if match and float(match.group(1)) > PLAYABLE else None

    learnable = numbers("DevConsole/skill-catalog.73.json") | numbers("DevConsole/creature-catalog.73.json")
    item_skills = numbers("DevConsole/item-use.73.json")
    monster_skills = numbers("DevConsole/monster-skills.73.json")
    obtainable = (numbers("DevConsole/market-catalog.73.json") | numbers("DevConsole/monster-drops.73.json")
                  | numbers("DevConsole/item-shop.73.json"))
    excluded = json.loads((ROOT / "Game/Services/client-later-content.json").read_text(encoding="utf-8"))

    report = ["| Resource | Marker | Reachable | Through |", "|---|---|---|---|"]
    skills = {as_int(r["id"]): r for r in rows("SkillResource")}
    for sid, row in sorted(skills.items()):
        marks = [v for v in (later(row["text_id"]), later(row["tooltip_id"]),
                             later(60000000 + as_int(row["state_id"])) if as_int(row["state_id"]) else None) if v]
        if not marks:
            continue
        by = [name for name, ok in (("tree", sid in learnable), ("item", sid in item_skills),
                                    ("monster", sid in monster_skills)) if ok]
        report.append(f"| skill {sid} (state {as_int(row['state_id']) or '—'}) | {max(marks)} | "
                      f"{'yes' if by else 'no'} | {', '.join(by) or '—'} |")
    for row in rows("ItemResource"):
        iid = as_int(row["id"])
        mark = later(row["name_id"]) or (later(60000000 + as_int(row["state_id"])) if as_int(row["state_id"]) else None)
        if mark:
            report.append(f"| item {iid} | {mark} | {'yes' if iid in obtainable else 'no'} | "
                          f"{'market, loot or shop' if iid in obtainable else '—'} |")
    for row in rows("QuestResource"):
        qid = as_int(row["id"])
        mark = later(80000000 + qid)
        if mark:
            report.append(f"| quest {qid} | {mark} | {'no' if qid in excluded['Quests'] else 'yes'} | "
                          f"{'removed (ClientLaterContent)' if qid in excluded['Quests'] else 'offered'} |")
    for row in rows("NpcResource"):
        nid = as_int(row["id"])
        mark = later(row["name_text_id"]) or later(row["text_id"])
        if mark:
            gone = nid in excluded["Npcs"]
            report.append(f"| NPC {nid} | {mark} | {'no' if gone else 'yes'} | {'removed' if gone else 'placed if its flag allows'} |")

    text = "\n".join(report) + "\n"
    if len(sys.argv) > 2:
        pathlib.Path(sys.argv[2]).write_text(text, encoding="utf-8")
    print(text)


if __name__ == "__main__":
    main()
