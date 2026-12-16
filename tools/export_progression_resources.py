"""Export the official title definitions, conditions and dungeon cells for the runtime catalogue.

The titles are an Epic 8 system kept by decision on this 7.3 server (no title table, window or packet in the 7.3
client), so the export takes the 9.4 tables and keeps what a 7.3 server can award:

- a title whose conditions can only be met through a resource the 7.3 client does not know (a 9.4 quest, monster,
  item or creature) is left out, and so is a title that needs a left-out title;
- each title carries its English name when the 7.3 client's db_string.rdb has it (titles 1-99), so the chat
  commands can show it.

    python tools/export_progression_resources.py --client-dir <extracted 7.3 client>

NAVIS_CLIENT73 can supply --client-dir.
"""
import argparse
import csv
import json
import os
from collections import defaultdict
from pathlib import Path

import client73_ids

ROOT = Path(__file__).resolve().parents[1]

# Condition category -> the client table its first value is an id of (StructTitleManager::UpdateTitleConditionBy...).
REFERENCES = {
    1001: 'MonsterResources',
    2001: 'ItemResources', 2201: 'ItemResources', 2401: 'ItemResources',
    3001: 'SummonResources', 3101: 'SummonResources', 3201: 'SummonResources', 3301: 'SummonResources',
    3901: 'SummonResources',
    4001: 'QuestResources', 4002: 'QuestResources',
    7001: 'SkillResources',
}
TITLE_OWNED = 8001


def types_kept(types, conditions, removed):
    """The condition types left once the removed titles go: a type only those titles used goes with them, a type
    no title uses stays (the official table carries it and the server keeps counting it)."""
    kept_use = {c['TypeId'] for c in conditions if c['TitleId'] not in removed}
    removed_use = {c['TypeId'] for c in conditions if c['TitleId'] in removed}
    return [t for t in types if t['Id'] in kept_use or t['Id'] not in removed_use]


def titles_out_of_reach(title_ids, types, conditions, known):
    """The titles no 7.3 player can earn: an open or achieve phase whose every group needs a missing resource or a
    left-out title. A condition the export cannot judge (script driven, unwired) never removes a title."""
    phases = defaultdict(lambda: defaultdict(list))
    for c in conditions:
        phases[(c['TitleId'], c['Achieve'])][c['Group']].append(c['TypeId'])

    removed = set()

    def impossible(type_id):
        kind = types.get(type_id)
        if kind is None:
            return False
        value = kind['Values'][0]
        if kind['Category'] == TITLE_OWNED:
            return value in removed or value not in title_ids
        table = REFERENCES.get(kind['Category'])
        return table is not None and value > 0 and value not in known[table]

    changed = True
    while changed:
        changed = False
        for title in title_ids - removed:
            for achieve in (False, True):
                groups = phases.get((title, achieve))
                if groups and all(any(impossible(t) for t in group) for group in groups.values()):
                    removed.add(title)
                    changed = True
                    break
    return removed


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('--client-dir', default=os.environ.get('NAVIS_CLIENT73'))
    args = parser.parse_args()
    if not args.client_dir:
        parser.error('--client-dir or NAVIS_CLIENT73 is required: the titles are filtered against the 7.3 client')
    known = client73_ids.client_ids(args.client_dir)
    names = client73_ids.string_texts(Path(args.client_dir) / 'db_string.rdb')

    def rows(name):
        with (ROOT / 'data/sqlserver/Arcadia' / f'{name}.csv').open(encoding='utf-8-sig') as stream:
            return list(csv.DictReader(stream))

    titles = [{'Id': int(r['id']), 'NameId': int(r['name_id']), 'Name': names.get(int(r['name_id']), ''),
               'Rate': int(r['rate']),
               'Types': [int(r[f'opt_type_{i}']) for i in range(8)],
               'Var1': [float(r[f'opt_var1_{i}']) for i in range(8)],
               'Var2': [float(r[f'opt_var2_{i}']) for i in range(8)],
               'Periodic': r['is_periodic'] == '1', 'Begin': r['begin_of_period'], 'End': r['end_of_period']}
              for r in rows('TitleResource')]
    types = [{'Id': int(r['id']), 'Category': int(r['category']),
              'Values': [int(r[f'value{i}']) for i in range(3)], 'Set': r['is_set'] == '1',
              'SkipDbUpdate': r['skip_db_update'] == '1'}
             for r in rows('TitleConditionTypeResource')]
    conditions = [{'TitleId': int(r['title_id']), 'Group': int(r['group_id']),
                   'TypeId': int(r['condition_type_id']), 'Count': int(r['count']),
                   'Achieve': r['is_archieve_condition'] == '1'} for r in rows('TitleConditionResource')]

    removed = titles_out_of_reach({t['Id'] for t in titles}, {t['Id']: t for t in types}, conditions, known)
    types = types_kept(types, conditions, removed)
    titles = [t for t in titles if t['Id'] not in removed]
    conditions = [c for c in conditions if c['TitleId'] not in removed]

    document = {
        'Titles': titles,
        'ConditionTypes': types,
        'Conditions': conditions,
        'DungeonCells': [{'Id': int(r['id']), 'X': int(r['seamless_x']), 'Y': int(r['seamless_y'])}
                         for r in rows('DungeonResource')]
    }
    output = ROOT / 'Game/Services/Progression/progression-resources.json'
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(document, ensure_ascii=False, separators=(',', ':')), encoding='utf-8')
    print({key: len(value) for key, value in document.items()}, 'left out (not earnable in 7.3):', sorted(removed))


if __name__ == '__main__':
    main()
