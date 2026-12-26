"""Export the official functions run when a quest is accepted, handed in or given up.

Usage: python tools/export_quest_scripts.py "<Epic 7 Part 4>/trunk"
QuestResource names them in script_start_text, script_end_text and script_drop_text (data/epic7/QuestResource.csv,
see import_epic7.py). Every function reachable from them by a call is kept; the menus they show lead to the dialogues
the server already serves. The generated resource holds official code: never commit it (tools/export_official_scripts.py).
"""
import csv
import json
import re
import sys
from pathlib import Path

from lua_functions import calls, closure, read_functions

# A name defined twice keeps its last definition, as the official server's own load order does.
FILES = ('NPC_Dungeon', 'NPC_QuestClient', 'NPC_Tutorial', 'NPC_Event', 'NPC_TeleportTown', 'NPC_JobChange',
         'ETC_dungeon_prop', 'NPC_Adventure_Guide', 'NPC_CreateGuild', 'NPC_CreatureEnchanter', 'NPC_FoodShop',
         'NPC_MerchantEquip', 'NPC_Storage')


def main():
    root = Path(__file__).resolve().parents[1]
    functions = {}
    for name in FILES:
        functions.update(read_functions(Path(sys.argv[1]) / f'{name}.lua'))

    # The Epic 7 files name these two without defining them, and their quests (1104, 1118) cannot be done without the parcel they
    # give: the definitions of the Epic 8 Part 1 Lua.
    for number, item in ((102, 1000022), (105, 1000026)):
        functions.setdefault(f'Quest_Link_{number}_1', f'function Quest_Link_{number}_1()\n\tlocal count = find_item( {item} )\n'
                                                       f'\tif count == 0 then\n\t\tinsert_item( {item}, 1 )\n\tend\nend')

    named = set()
    with open(root / 'data/epic7/QuestResource.csv', encoding='utf-8', newline='') as quests:
        for row in csv.DictReader(quests):
            for column in ('script_start_text', 'script_end_text', 'script_drop_text'):
                if row[column].strip() not in ('', '0'):
                    named.add(row[column].split('(')[0].strip())

    undefined = sorted(named - functions.keys())
    # A menu's trigger is a string: it is served by the dialogues, not called from here.
    selected = closure(functions, named, lambda body: calls(re.sub(r'"[^"\n]*"', '""', body)))

    resource = root / 'Game/Scripting/Scripts/quest_scripts.json'
    resource.write_text(json.dumps({name: functions[name] for name in sorted(selected)}, ensure_ascii=True, indent=2) + '\n',
                        encoding='utf-8')
    print(f'{len(named)} quest functions, {len(undefined)} without a definition ({", ".join(undefined)}); '
          f'exported {len(selected)} to {resource.name}')


if __name__ == '__main__':
    main()
