"""Export the official guild officer and dungeon siege manager dialogues.

Usage: python tools/export_guild_dialogs.py "<Epic 7 Part 4>/trunk"
The Epic 7 Part 4 scripts are the closest to the 7.3 client (NPC_CreateGuild.lua, NPC_QuestClient.lua). Every function
reachable from the officers' contacts (NPC_CreateGuild_*_contact) and from NPC_dungeon_siege_manager_contact is kept —
called directly or advertised as a menu trigger — plus the two window callbacks the server calls itself
(on_create_guild, on_create_alliance). The generated resource holds official code: never commit it (tools/export_official_scripts.py).
"""
import json
import re
import sys
from pathlib import Path

from lua_functions import closure, read_functions

source = Path(sys.argv[1])
functions = {}
for filename in ('NPC_CreateGuild.lua', 'NPC_QuestClient.lua'):
    for name, body in read_functions(source / filename).items():
        functions.setdefault(name, body)

roots = {name for name in functions if re.fullmatch(r'NPC_CreateGuild_\w+_contact', name)}
roots.update(('NPC_dungeon_siege_manager_contact', 'on_create_guild', 'on_create_alliance'))
selected = closure(functions, roots)

resource = Path(__file__).resolve().parents[1] / 'Game/Scripting/Scripts/guild_dialogs.json'
resource.write_text(json.dumps({name: functions[name] for name in sorted(selected)}, ensure_ascii=True, indent=2) + '\n',
                    encoding='utf-8')
print(f'Exported {len(selected)} official functions to {resource.name}')
