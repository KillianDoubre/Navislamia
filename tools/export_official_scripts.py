"""Write the seven script files the server takes from the official Lua (Game/Scripting/Scripts, ignored by git).

Usage: python tools/export_official_scripts.py [--epic7 "<Epic 7 Part 4>"] [--official "<folder>"]

They hold official code, which this repository never contains: you need your own copy of the official sources. By default
both folders stand beside the repository. What is read in them:

  <Epic 7 Part 4>/trunk/                                     *.lua
  <Epic 7 Part 4>/trunk_testserver/MonsterResource.rdu       only when data/epic7 has no MonsterResource.csv
  <Epic 7 Part 4>/branches/Live/                             NPC_TeleportTown.lua, NPCResource.rdu, QuestResource.rdu (same)
  <official>/Epic 8 Part 1/trunk/Server/Script/Lua/          *.lua
  <official>/Epic 8 Part 1/branches/Binary/Server/Resource/Script/   *.lua
  <official>/Epic 8 Part 2/trunk/Server/                     RDU/EventAreaResource.rdu, Resource/Script/*.lua
  <official>/program/server/GameServer/Resource/Script/      *.lua

Build the servers again afterwards: the files are embedded in them.
"""
import argparse
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('--epic7', type=Path, default=ROOT.parent / 'Epic 7 Part 4')
    parser.add_argument('--official', type=Path, default=ROOT.parent / 'Rappelz/Rappelz')
    args = parser.parse_args()
    trunk, live = args.epic7 / 'trunk', args.epic7 / 'branches/Live'
    epic8, epic8_2 = args.official / 'Epic 8 Part 1', args.official / 'Epic 8 Part 2/trunk/Server'
    server = args.official / 'program/server/GameServer/Resource/Script'
    data = ROOT / 'data/epic7'

    steps = [(['rdu.py', source, '--csv', data / f'{source.stem}.csv'])
             for source in (args.epic7 / 'trunk_testserver/MonsterResource.rdu', live / 'QuestResource.rdu', live / 'NPCResource.rdu')
             if not (data / f'{source.stem}.csv').exists()]
    # The pages leave out what the dialogues and the guilds already serve: after them.
    steps += [['export_npc_runtime.py', server, live, epic8 / 'trunk/Server/Script/Lua'],
              ['export_guild_dialogs.py', trunk],
              ['export_npc_pages.py', trunk, epic8 / 'branches/Binary/Server/Resource/Script'],
              ['export_quest_scripts.py', trunk],
              ['export_monster_death_scripts.py', trunk],
              ['export_event_areas.py', epic8_2 / 'RDU/EventAreaResource.rdu', trunk, epic8_2 / 'Resource/Script'],
              ['import_monster_triggers.py', server / 'ETC_run_monster_skill.lua']]
    missing = sorted({str(a) for _, *paths in steps for a in paths if isinstance(a, Path) and a.suffix != '.csv' and not a.exists()})
    if missing:
        sys.exit('Not found in the official sources, nothing was written:\n  ' + '\n  '.join(missing))

    data.mkdir(parents=True, exist_ok=True)
    (ROOT / 'Game/Scripting/Scripts').mkdir(parents=True, exist_ok=True)
    for script, *arguments in steps:
        print(f'== {script}', flush=True)
        subprocess.run([sys.executable, str(ROOT / 'tools' / script), *map(str, arguments)], check=True)


if __name__ == '__main__':
    main()
