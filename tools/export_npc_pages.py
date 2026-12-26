"""Export the official dialogue pages that decide or do something, for the NPCs of the 7.3 dialogue catalogue.

Usage: python tools/export_npc_pages.py "<Epic 7 Part 4>/trunk" "<Epic 8 Part 1>/branches/Binary/Server/Resource/Script"

npc-dialogs.73.json holds one page per function: every branch of a condition at once, and none of its actions. A page is
exported when it has a condition, acts, or builds an entry of its menu; the others stay catalogue pages. The Epic 7 Lua
wins, the Epic 8 one completes it (the merchants, the jewellers, the camp guides are only there). Only the NPCs that stand
count (NpcSpawnRules), and an event's pages stay out: data/epic7/NPCResource.csv tells the periods (see import_epic7.py).
The generated resource holds official code: never commit it (tools/export_official_scripts.py).
"""
import csv
import json
import re
import sys
from pathlib import Path

from lua_functions import calls, functions_of, read_source

root = Path(__file__).resolve().parents[1]

# Pages the server builds itself: JobChangeService, TownTeleportRules, CreatureDialogService, HuntaholicService.
OTHER_FILES = {'NPC_JobChange.lua', 'NPC_TeleportTown.lua', 'NPC_CreateGuild.lua'}
OTHER_PAGES = re.compile(r'Run_JobChange|NPC_Tutorial_(Change_job|Change_race|Job_Change)|Quest_Link_6_3$|NPC_JobChange|'
                         r'NPC_TeleportField_Beginner|is_premium$|hunterholic_jpbox_sell$|'
                         r'Creature_(Evolution|Management|Heal|Revival)|NPC_Creature_Evolution')

# Pages nothing standing leads to by itself: the way out of the Abyss, where the bots are locked up, the channels of the
# trainees' island (TownTeleportRules builds the menu) and Halloween, whose NPCs stand while GameRules:Events opens it.
WANTED = ('NPC_hell_contact', 'RunTeleport_Auto_TO_City', 'Teleport_channel', 'npc_holloween_event_contact',
          'npc_wonderland_event_contact', 'npc_wonderland_teleport_contact', 'RunTeleport_Wonderland')

# Epic 8 merged the grocers' markets; the market of the Epic 7 table each of them stands for.
MARKETS = {
    'NPC_Merchant_Etc2_lakcity_contact': 'flat_sum_deva_etc',
    'NPC_Merchant_Etc2_asura_contact': 'flat_sum_asura_etc',
    'NPC_Merchant_Etc2_gaia_contact': 'flat_sum_gaia_etc',
    'NPC_Merchant_Etc2_Rondoh_contact': 'flat_sum_rondoh_etc',
    'NPC_Merchant_Etc_Secroute_contact': 'secroute_etc',
}

ACTIONS = re.compile(r'\b(add_state|remove_state|insert_item|delete_item|set_flag|del_flag|cprint|message|force_start_quest|'
                     r'show_quest_info_without_npc|warp|set_value|sv|gv|set_quest_status|sconv|quest_text_without_quest_menu)\s*\(')


def read_folder(folder):
    functions, variables = {}, {}
    for path in sorted(folder.glob('*.lua')):
        text = read_source(path)
        # A table written outside of the functions starts its line; the pages that read it get a copy.
        for match in re.finditer(r'^(\w+)[ \t]*=[ \t]*(\{.*?\})[ \t]*\n(?=[ \t]*\n|\w+[ \t]*=|function)', text, re.M | re.S):
            variables[match[1]] = re.sub(r'\s+', ' ', match[2])
        functions.update({name: (path.name, body) for name, body in functions_of(text).items()})
    return functions, variables


epic8, variables = read_folder(Path(sys.argv[2]))
epic7, own = read_folder(Path(sys.argv[1]))
functions = {**epic8, **epic7}
variables.update(own)

catalog = json.loads((root / 'DevConsole/npc-dialogs.73.json').read_text(encoding='utf-8-sig'))['NpcDialogCatalog']
scripts = root / 'Game/Scripting/Scripts'
served = set()
for name in ('npc_dialogs.json', 'guild_dialogs.json'):
    served |= json.loads((scripts / name).read_text(encoding='utf-8')).keys()


LIVE_SERVER = 1 << 30
client_flags = json.loads((root / 'Game/Services/npc-client-flags.json').read_text(encoding='utf-8'))
events = json.loads((root / 'Game/Services/npc-event-menus.json').read_text(encoding='utf-8'))
with open(root / 'data/epic7/NPCResource.csv', encoding='utf-8', newline='') as rows:
    standing = {row['id'] for row in csv.DictReader(rows)
                if row['id'] in client_flags and row['id'] not in events['Npcs'] and row['is_periodic'] in ('', '0')
                and not (int(client_flags[row['id']]) | int(row['local_flag'] or 0)) & (1 | LIVE_SERVER)}


def market_names(node):
    if isinstance(node, dict):
        yield from ([node['Name']] if isinstance(node.get('Name'), str) else [])
        for value in node.values():
            yield from market_names(value)
    elif isinstance(node, list):
        for value in node:
            yield from market_names(value)


markets = {name.lower() for name in
           market_names(json.loads((root / 'DevConsole/market-catalog.73.json').read_text(encoding='utf-8-sig')))}


def cashless(body):
    """The branch of a server without a paid shop: the one the market catalogue is made of."""
    return re.sub(r'if\s+get_env\(\s*"game\.cash_usable_server"\s*\)\s*==\s*0\s+then(.*?)else(.*?)\bend\b', r'\1', body, flags=re.S)


def excluded(name):
    return name in served or name in events['Menus'] or name not in functions or functions[name][0] in OTHER_FILES or OTHER_PAGES.search(name)


selected, seen = {}, set()
pending = [contact.split('(')[0].strip() for npc, contact in catalog['Npcs'].items() if npc in standing]
without_market = []
while pending:
    name = pending.pop()
    if name in seen or excluded(name):
        continue
    seen.add(name)
    body = cashless(functions[name][1])
    if name in MARKETS:
        body = re.sub(r"open_market\(\s*'\w+'\s*\)", f"open_market( '{MARKETS[name]}' )", body)
    pending += [call for call in calls(body) if call in functions]
    builds = re.search(r'dlg_menu\((?![^\n]*,\s*(?:"[^"\n]*"|\'[^\'\n]*\')\s*\))', body)
    if not (re.search(r'\bif\b', body) or ACTIONS.search(body) or builds or name in MARKETS):
        continue
    absent = [m for m in re.findall(r"open_market\(\s*'(\w+)'", body) if m.lower() not in markets]
    if absent:
        without_market.append(f'{name}: {", ".join(absent)}')
        continue
    used = [v for v in variables if re.search(rf'\b{v}\b', body)]
    if used:
        head, rest = body.split('\n', 1)
        body = head + '\n' + '\n'.join(f'\tlocal {v} = {variables[v]}' for v in used) + '\n' + rest
    selected[name] = body

# The functions a page calls directly run in its sandbox: they come along even when they decide nothing.
pending = list(selected)
while pending:
    code = re.sub(r'"[^"\n]*"|\'[^\'\n]*\'', '""', selected[pending.pop()])
    for call in calls(code):
        if call in functions and call not in selected and call not in served and call != 'is_premium':
            selected[call] = cashless(functions[call][1])
            pending.append(call)

for name in WANTED:
    if name not in served:
        selected[name] = cashless(functions[name][1])

# A menu entry written with the function of the text: the gatekeeper said "Another question..." instead of asking for a key.
gatekeeper = 'npc_wonderland_event_contact'
selected[gatekeeper] = re.sub(r'\n[^\n]*dlg_text_without_quest_menu\(\s*"@90010003"[^\n]*', '', selected[gatekeeper])

resource = scripts / 'npc_pages.json'
resource.write_text(json.dumps(dict(sorted(selected.items())), ensure_ascii=True, indent=2) + '\n', encoding='utf-8')
print(f'Exported {len(selected)} pages to {resource.name}')
print('Left to the catalogue, their market is not in the 7.3 table:', *without_market, sep='\n  ')
