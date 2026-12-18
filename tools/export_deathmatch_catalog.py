"""Export DeathmatchResource (8 arenas: 7 ranked level tiers + 1 free zone) to an embedded JSON catalog.

Usage: python tools/export_deathmatch_catalog.py [<DeathmatchResource.csv>]

Writes Game/Services/Deathmatch/deathmatch-resources.json (embedded):
[{"Id": 1, "Type": 1, "MinLevel": 1, "MaxLevel": 19, "Spawns": [{"X": 196404, "Y": 110231}, ...]}, ...]
"""
import csv
import json
import sys
from pathlib import Path

root = Path(__file__).resolve().parents[1]
source = Path(sys.argv[1]) if len(sys.argv) > 1 else root / 'data/sqlserver/Arcadia/DeathmatchResource.csv'

zones = []
with open(source, encoding='utf-8', newline='') as file:
    for row in csv.DictReader(file):
        spawns = []
        for i in range(1, 6):
            x, y = int(row[f'x{i}'] or 0), int(row[f'y{i}'] or 0)
            if x != 0 or y != 0:
                spawns.append({'X': x, 'Y': y})
        zones.append({
            'Id': int(row['id']),
            'Type': int(row['deathmatch_type']),
            'MinLevel': int(row['min_level']),
            'MaxLevel': int(row['max_level']),
            'Spawns': spawns,
        })

zones.sort(key=lambda z: z['Id'])
target = root / 'Game/Services/Deathmatch/deathmatch-resources.json'
target.parent.mkdir(parents=True, exist_ok=True)
lines = [f'  {json.dumps(zone)}' for zone in zones]
target.write_text('[\n' + ',\n'.join(lines) + '\n]\n', encoding='utf-8', newline='\n')
print(f'{len(zones)} deathmatch zones exported to {target}')
