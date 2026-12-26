"""What a worn item gives beyond its own options: enhancement, item effects, sets.

Usage: python tools/export_item_growth.py [<Epic 7 CSV directory>]      (tools/rdu.py writes data/epic7)

StructCreature::applyItemEffect and _applyEffect read, besides base_type/opt_type (already in ItemResources):
  enhance_0/enhance_1: an option type and what each of the enhancements 1-4, 5-8, 9-12 and 13-20 adds to it;
  effect_id: rows of ItemEffectResource, either four (option type, var1, var2) triplets (effect_type 2) or a state effect
  the wearer has as long as it wears the item (effect_type 3);
  set_id/set_part_flag: rows of SetItemEffectResource, given when every part of the row's mask is worn.

Writes Game/Services/Stats/item-growth.json (embedded). Items sharing the same enhancement are written once.
"""
import csv
import json
import sys
from pathlib import Path

root = Path(__file__).resolve().parents[1]
source = Path(sys.argv[1]) if len(sys.argv) > 1 else root / 'data/epic7'
SOULSTONE, NOT_WORN, EQUIPMENT_ON_BELT = '401', '-1', '140'
OPTIONAL, STATE = 2, 3


def rows(table):
    with open(source / f'{table}.csv', encoding='utf-8-sig', newline='') as file:
        yield from csv.DictReader(file)


def number(text):
    value = float(text or 0)
    return int(value) if value.is_integer() else value


def options(row, kind):
    return [[int(row[f'{kind}_type_{i}']), number(row[f'{kind}_var1_{i}']), number(row[f'{kind}_var2_{i}'])]
            for i in range(4) if row[f'{kind}_type_{i}'] not in ('', '0')]


enhance, effect_items, set_items, used = {}, {}, {}, set()
for item in rows('ItemResource'):
    if item['wear_type'] == NOT_WORN and item['class'] != SOULSTONE:
        continue
    slots = tuple((int(item[f'enhance_{i}_id']),) + tuple(number(item[f'enhance_{i}_0{j}']) for j in range(1, 5))
                  for i in range(2) if item[f'enhance_{i}_id'] not in ('', '0'))
    slots = tuple(slot for slot in slots if any(slot[1:]))
    if slots:
        enhance.setdefault(slots, []).append(int(item['id']))
    # The boss cards of the belt have their own list (export_belt_equipment.py).
    if item['effect_id'] not in ('', '0') and item['group'] != EQUIPMENT_ON_BELT:
        effect_items.setdefault(int(item['effect_id']), []).append(int(item['id']))
        used.add(int(item['effect_id']))
    if item['set_id'] not in ('', '0') and item['set_part_flag'] not in ('', '0'):
        set_items.setdefault(int(item['set_id']), []).append([int(item['id']), int(item['set_part_flag'])])

sets = []
for row in rows('SetItemEffectResource'):
    effect = int(row['effect_id'])
    used.add(effect)
    sets.append({'Set': int(row['set_id']), 'Parts': int(row['set_part_id']), 'Options': options(row, 'base') + options(row, 'opt'),
                 'Effect': effect})

effects = {}
for row in sorted(rows('ItemEffectResource'), key=lambda r: (int(r['id']), int(r['ordinal_id']))):
    if int(row['id']) not in used:
        continue
    kind = int(row['effect_type'])
    if kind not in (OPTIONAL, STATE):
        sys.exit(f"effect {row['id']}: effect_type {kind} is not handled")
    values = [number(row[f'value_{i}']) for i in range(20)]
    while values and values[-1] == 0:
        values.pop()
    effects.setdefault(int(row['id']), []).append({
        'State': int(row['effect_id']) if kind == STATE else 0, 'Level': int(row['effect_level']),
        'Min': int(row['min_level']), 'Max': int(row['max_level']), 'Values': values})

target = root / 'Game/Services/Stats/item-growth.json'
with open(target, 'w', encoding='utf-8', newline='\n') as file:
    lines = lambda entries: '[\n' + ',\n'.join('  ' + json.dumps(e, separators=(',', ':')) for e in entries) + '\n ]'
    file.write('{\n "Enhance": ' + lines({'Slots': k, 'Items': v} for k, v in enhance.items()))
    file.write(',\n "Effects": ' + lines({'Id': k, 'Rows': v, 'Items': effect_items.get(k, [])} for k, v in effects.items()))
    file.write(',\n "SetItems": ' + lines({'Set': k, 'Items': v} for k, v in set_items.items() if any(s['Set'] == k for s in sets)))
    file.write(',\n "Sets": ' + lines(sets) + '\n}\n')
print(f'{target.relative_to(root)}: {len(enhance)} enhancements, {len(effects)} effects, {len(sets)} set rows,'
      f' {target.stat().st_size // 1024} KiB')
