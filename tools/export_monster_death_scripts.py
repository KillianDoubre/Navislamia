"""Export what a monster's death runs for its killer (MonsterResource.script_on_dead).

Usage: python tools/export_monster_death_scripts.py "<Epic 7 Part 4>/trunk"
Reads data/epic7/MonsterResource.csv (see import_epic7.py) and the official functions it names. Left out: the functions with
an empty body, and the stones a secret dungeon's boss leaves (add_field_prop), which export_dungeon_resources.py exports.
The generated resource holds official code: never commit it (tools/export_official_scripts.py).
"""
import csv
import json
import sys
from pathlib import Path

from lua_functions import read_functions

FILES = ('NPC_Dungeon', 'NPC_QuestClient', 'NPC_Tutorial', 'NPC_Event')


def main():
    root = Path(__file__).resolve().parents[1]
    functions = {}
    for name in FILES:
        functions.update(read_functions(Path(sys.argv[1]) / f'{name}.lua'))

    csv.field_size_limit(10 ** 8)
    scripts, used, left = {}, {}, set()
    with open(root / 'data/epic7/MonsterResource.csv', encoding='utf-8', newline='') as monsters:
        for row in csv.DictReader(monsters):
            script = ' '.join(row['script_on_dead'].split())
            name = script.split('(')[0].strip()
            if name in ('', '0', 'add_field_prop'):
                continue
            if name != 'add_npc':
                # "function name()" and "end" alone do nothing.
                if len(functions.get(name, '').splitlines()) <= 2:
                    left.add(name)
                    continue
                used[name] = functions[name]
            scripts.setdefault(script, []).append(int(row['id']))

    resource = root / 'Game/Scripting/Scripts/monster_deaths.json'
    resource.write_text(json.dumps({'Scripts': {script: sorted(ids) for script, ids in sorted(scripts.items())},
                                    'Functions': dict(sorted(used.items()))}, ensure_ascii=True) + '\n', encoding='utf-8')
    print(f'{sum(map(len, scripts.values()))} monsters, {len(scripts)} scripts; {len(left)} functions do nothing')


if __name__ == '__main__':
    main()
