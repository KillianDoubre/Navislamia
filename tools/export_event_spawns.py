"""The monsters an event brings: the groups of monster_respawn.lua that only stand while its flag is up.

Usage: python tools/export_event_spawns.py <Epic 7 monster_respawn.lua> [<directory of the .nfs>] [<client tables>]

The script answers a map's box with "elseif ID == 1200061 and halloween_on == 1": the five Wonderland maps (the
graveyards 7_0, 9_0 and 11_0, the nightmares 10_0 and 12_0) hold such groups alone. Import-MonsterSpawns.ps1 reads the
unconditional branches only, so those maps stood empty. The boxes, the counts and the filter by the client's own
monsters are that importer's. The first branch of a group is the one the script reaches ("other_drop" is 0 in it).

Writes Game/Services/event-monster-spawns.json (embedded), read when GameRules:Events names the event.
"""
import json
import math
import re
import struct
import sys
from pathlib import Path

root = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root / 'tools'))
from client73_ids import monster_ids

FLAGS = {'halloween_on': 'Halloween'}
TILE, MAP = 42, 16128
DENSITY = [0.54, 0.36, 0.27, 0.2, 0.15, 0.1]


def numbers(body, name, default):
    match = re.search(rf'(?m)^\s*{name}\s*=\s*\{{([^}}]*)\}}', body)
    return [float(n) for n in re.findall(r'-?\d+(?:\.\d+)?', match[1])] if match else default


def read_groups(path):
    text = path.read_text(encoding='cp949', errors='replace')
    branches = list(re.finditer(r'(?m)^\s*(?:if|elseif)\s+ID\s*==\s*(\d+)\s+(?:and\s+(\w+)\s*==\s*1\s+)?then', text))
    groups = {}
    for index, branch in enumerate(branches):
        if branch[2] not in FLAGS or int(branch[1]) in groups:
            continue
        end = branches[index + 1].start() if index + 1 < len(branches) else len(text)
        body = text[branch.end():end]
        groups[int(branch[1])] = (FLAGS[branch[2]], numbers(body, 'monster_ID', []), numbers(body, 'density', DENSITY),
                                  numbers(body, 'Raremob_ID', []), numbers(body, 'Raremob_count', [1, 1, 1, 1]))
    return groups


def read_boxes(path):
    """(group, left, top, right, bottom) of every box of the map that calls a group."""
    data = path.read_bytes()
    if len(data) < 44 or data[:14] != b'nFlavor Script':
        return
    tile_x, tile_y = (int(part) for part in re.match(r'(?i)m(\d{3})_(\d{3})', path.name).groups())
    count, offset = struct.unpack_from('<i', data, 32)[0], 36
    boxes = []
    for _ in range(count):
        left, top, right, bottom, name = struct.unpack_from('<5i', data, offset)
        offset += 20 + name
        boxes.append((left * TILE + tile_x * MAP, top * TILE + tile_y * MAP, right * TILE + tile_x * MAP, bottom * TILE + tile_y * MAP))
    scripted, offset = struct.unpack_from('<i', data, offset)[0], offset + 4
    for _ in range(scripted):
        box, scripts = struct.unpack_from('<2i', data, offset)
        offset += 8
        for _ in range(scripts):
            length = struct.unpack_from('<2i', data, offset)[1]
            call = re.match(rb'\s*mob\s*\(\s*(\d+)', data[offset + 8:offset + 8 + length])
            offset += 8 + length
            if call and 0 <= box < len(boxes):
                yield int(call[1]), *boxes[box]


def main():
    groups = read_groups(Path(sys.argv[1]))
    maps = Path(sys.argv[2]) if len(sys.argv) > 2 else root / 'DevConsole/Maps'
    known = monster_ids(sys.argv[3] if len(sys.argv) > 3 else root / 'artifacts/client73')
    areas, unknown = [], set()
    for path in sorted(maps.glob('*.nfs')):
        for group, left, top, right, bottom in read_boxes(path):
            if group not in groups:
                continue
            event, monsters, density, rare, rare_count = groups[group]
            size, population = abs((right - left) * (bottom - top)), {}
            wanted = [(int(m), max(1, math.floor(size / 130000 * (density[i] if i < len(density) else 0) + 0.5))) for i, m in enumerate(monsters)]
            wanted += [(int(m), int(rare_count[i]) if i < len(rare_count) else 1) for i, m in enumerate(rare)]
            for monster, amount in wanted:
                if monster == 0:
                    continue
                if monster not in known:
                    unknown.add(monster)
                    continue
                population[monster] = population.get(monster, 0) + amount
            if population:
                areas.append({'Event': event, 'Map': path.name, 'SpawnGroupId': group, 'Left': left, 'Top': top, 'Right': right,
                              'Bottom': bottom, 'Monsters': [{'ResourceId': m, 'Count': population[m]} for m in sorted(population)]})
    output = root / 'Game/Services/event-monster-spawns.json'
    output.write_text('[\n' + ',\n'.join(json.dumps(area, separators=(',', ':')) for area in areas) + '\n]\n', encoding='utf-8')
    total = sum(m['Count'] for a in areas for m in a['Monsters'])
    print(f'{len(areas)} areas over {sorted({a["Map"] for a in areas})}, {total} monsters, '
          f'{len(unknown)} ids unknown to the client {sorted(unknown)[:10]} -> {output.relative_to(root)}')


if __name__ == '__main__':
    main()
