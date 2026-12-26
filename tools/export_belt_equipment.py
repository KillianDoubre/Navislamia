"""What the boss cards of the belt give: the ItemEffectResource rows of GROUP_EQUIPMENT_ON_BELT.

Usage: python tools/export_belt_equipment.py [<Epic 7 CSV directory>]      (tools/rdu.py writes data/epic7)

A boss card carries no option of its own; its effect_id names rows of ItemEffectResource. Three kinds are read
(StructPlayer::onApplyStat, applyBeltStat and _applyEffect):
  effect_type 2, effect_id 2: up to four (option type, var1, var2) triplets, the values of an ordinary item option;
  effect_type 3, effect_id 36-39: a state put on at a hit, the twenty values of a state trigger (StateProcs);
  effect_type 3, effect_id 203: up to six (skill_id, added_level, restricted_to_type) triplets granted while active.

Writes Game/Services/Belt/belt-equipment.json (embedded):
{"item id": {"Options": [[type, var1, var2], ...], "Procs": [...], "Skills": [{"SkillId": ..., "Level": ..., "RestrictedToType": ...}]}}.
"""
import csv
import json
import sys
from pathlib import Path

root = Path(__file__).resolve().parents[1]
source = Path(sys.argv[1]) if len(sys.argv) > 1 else root / 'data/epic7'
EQUIPMENT_ON_BELT = '140'


def rows(table):
    with open(source / f'{table}.csv', encoding='utf-8', newline='') as file:
        yield from csv.DictReader(file)


def number(text):
    value = float(text or 0)
    return int(value) if value.is_integer() else value


effects = {}
for row in rows('ItemEffectResource'):
    effects.setdefault(row['id'], []).append(row)

result = {}
for item in rows('ItemResource'):
    if item['group'] != EQUIPMENT_ON_BELT or item['effect_id'] in ('', '0'):
        continue
    card = {'Options': [], 'Procs': [], 'Skills': []}
    for row in sorted(effects.get(item['effect_id'], []), key=lambda r: int(r['ordinal_id'])):
        kind, effect = int(row['effect_type']), int(row['effect_id'])
        values = [number(row[f'value_{i}']) for i in range(20)]
        if (row['min_level'], row['max_level']) != ('0', '0'):
            sys.exit(f"item {item['id']}: an effect bounded by level is not handled")
        if kind == 2 and effect == 2:
            card['Options'] += [values[i:i + 3] for i in range(0, 12, 3) if values[i]]
        elif kind == 3 and 36 <= effect <= 39:
            # A per-level value needs a level; a row without one has none, and level 1 then changes nothing.
            card['Procs'].append({'Effect': effect, 'Level': max(1, int(row['effect_level'])), 'Values': values})
        elif kind == 3 and effect == 203:
            for i in range(0, 18, 3):
                skill_id, level, restricted = values[i], values[i + 1], values[i + 2]
                if skill_id and level > 0:
                    card['Skills'].append({
                        'SkillId': int(skill_id),
                        'Level': int(level),
                        'RestrictedToType': bool(restricted),
                    })
        else:
            sys.exit(f"item {item['id']}: unknown effect {kind}/{effect}")
    if not card['Skills']:
        del card['Skills']
    result[item['id']] = card

target = root / 'Game/Services/Belt/belt-equipment.json'
lines = [f'  {json.dumps(key)}: {json.dumps(value)}' for key, value in sorted(result.items(), key=lambda kv: int(kv[0]))]
target.write_text('{\n' + ',\n'.join(lines) + '\n}\n', encoding='utf-8', newline='\n')
print(f'{len(result)} boss cards')
