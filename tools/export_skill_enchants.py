"""Export all EF_ENHANCE_SKILL (effect_type 32011) master-class skill enchant rows from SkillResource.csv.

Usage: python tools/export_skill_enchants.py [<Epic 7 CSV directory>]

Each 32011 row modifies its skill_enchant_link_id target skill by adding its non-zero deltas
(cost_mp, cost_mp_per_skl, delay_cast_per_skl, delay_cooltime, hit_bonus, probability_on_hit,
state_level_base, state_level_per_skl, state_second, state_second_per_level, and var1..var20).
Writes Game/Services/Stats/skill-enchants.json (embedded as Navislamia.SkillEnchants.json).
"""
import csv
import json
import sys
from pathlib import Path

root = Path(__file__).resolve().parents[1]
source = Path(sys.argv[1]) if len(sys.argv) > 1 else root / 'data/epic7'


def num(text):
    value = float(text or 0)
    return int(value) if value.is_integer() else value


enchants = []
with open(source / 'SkillResource.csv', encoding='utf-8-sig', newline='') as f:
    for row in csv.DictReader(f):
        if row.get('effect_type') != '32011':
            continue
        link_id = int(row.get('skill_enchant_link_id') or 0)
        if link_id <= 0:
            continue
        entry = {
            'EnchantId': int(row['id']),
            'TargetId': link_id,
        }
        for src, dst in [
            ('cost_mp', 'CostMp'),
            ('cost_mp_per_skl', 'CostMpPerSkl'),
            ('delay_cast_per_skl', 'DelayCastPerSkl'),
            ('delay_cooltime', 'DelayCooltime'),
            ('hit_bonus', 'HitBonus'),
            ('probability_on_hit', 'ProbabilityOnHit'),
            ('state_level_base', 'StateLevelBase'),
            ('state_level_per_skl', 'StateLevelPerSkl'),
            ('state_second', 'StateSecond'),
            ('state_second_per_level', 'StateSecondPerLevel'),
        ]:
            val = num(row.get(src))
            if val != 0:
                entry[dst] = val
        vars_delta = {}
        for i in range(1, 21):
            val = num(row.get(f'var{i}'))
            if val != 0:
                vars_delta[str(i - 1)] = val
        if vars_delta:
            entry['Vars'] = vars_delta
        enchants.append(entry)

enchants.sort(key=lambda e: (e['TargetId'], e['EnchantId']))
target = root / 'Game/Services/Stats/skill-enchants.json'
lines = [f'  {json.dumps(e)}' for e in enchants]
target.write_text('[\n' + ',\n'.join(lines) + '\n]\n', encoding='utf-8', newline='\n')
print(f'{len(enchants)} skill enchants exported to {target}')
