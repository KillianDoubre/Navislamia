"""Write again every generated catalogue the repository holds (DevConsole/*.73.json, Game/Services/**/*.json), in order.

Usage: python tools/export_catalogs.py --client <folder of the 7.3 client> [--client-tables artifacts/client73]
           [--epic7 "<Epic 7 Part 4>"] [--official "<folder>"] [--only <part of a script's name>] [--list]

One place says what each exporter reads and after which other it runs; each still runs alone. Needed: data/epic7 (tools/rdu.py),
data/sqlserver/Arcadia (tools/Export-SqlServerData.ps1), the tables of the client (tools/extract_client.py) and the official
sources, which stand beside the repository by default. `git diff` then shows what moved: with unchanged sources, nothing does but
the dates of generation. The scripts of the server (official Lua) are export_official_scripts.py's, to run after this one.

Not here, because their sources are not files beside the repository: field-props.73.json (tools/Export-FieldProps, then
export_field_prop_rules.py), monster-spawns.73.json (Import-MonsterSpawns.ps1, then export_training_grounds.py), the first import
of npc-dialogs.73.json (import_npc_dialogs.py). item-shop.73.json is written by hand.
"""
import argparse
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def steps(epic7, official, client, tables):
    script = official / 'program/server/GameServer/Resource/Script'
    live, items = epic7 / 'branches/Live', tables / 'db_item.rdb'
    return [
        # The dialogues first: the merchants' menus, then the events' entries, are found in them.
        ['export_town_teleporters.py', '--lua', live / 'NPC_TeleportTown.lua', '--npcs', ROOT / 'data/epic7/NPCResource.csv',
         '--catalog', ROOT / 'DevConsole/npc-dialogs.73.json'],
        ['export_market_catalog.py', epic7, '--client-items', items],
        ['export_npc_event_menus.py', script, live],
        ['export_npc_client_flags.py', tables],
        ['export_dungeon_resources.py', '--lua', epic7 / 'trunk/ETC_dungeon_prop.lua', '--server-init-lua', script / 'server_init.lua',
         '--random-respawn-lua', script / 'random_respawn.lua'],
        # Reads the instances of the dungeons.
        ['export_client_later_content.py', tables, client],
        ['export_client_exp.py', tables],
        ['export_client_state_icons.py', tables],
        ['export_progression_resources.py', '--client-dir', tables],
        ['export_auction_catalog.py', '--client-items', items],
        ['export_monster_drops.py', '--client-items', items],
        ['export_monster_roaming.py', '--lua', epic7 / 'trunk/monster_roaming.lua', '--client-dir', tables],
        ['export_monster_skills.py'],
        ['export_creature_catalog.py'],
        ['export_creature_farm_costs.py', tables / 'db_creaturefarm.rdb'],
        ['export_pet_catalog.py', tables / 'db_pet.rdb'],
        ['export_skill_catalog.py', '--client-tables', tables],
        ['export_skill_enchants.py'],
        ['export_item_use_catalog.py'],
        ['export_item_growth.py'],
        ['export_belt_equipment.py'],
        ['export_huntaholic_catalog.py'],
        ['export_deathmatch_catalog.py'],
    ]


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('--client', type=Path, required=True, help='the folder that holds data.000')
    parser.add_argument('--client-tables', type=Path, default=ROOT / 'artifacts/client73')
    parser.add_argument('--epic7', type=Path, default=ROOT.parent / 'Epic 7 Part 4')
    parser.add_argument('--official', type=Path, default=ROOT.parent / 'Rappelz/Rappelz')
    parser.add_argument('--only', default='')
    parser.add_argument('--list', action='store_true', help='show the commands without running them')
    args = parser.parse_args()
    chosen = [step for step in steps(args.epic7, args.official, args.client, args.client_tables) if args.only in step[0]]
    missing = sorted({str(a) for step in chosen for a in step if isinstance(a, Path) and not a.exists()})
    if missing and not args.list:
        sys.exit('Not found, nothing was written:\n  ' + '\n  '.join(missing))
    for name, *arguments in chosen:
        print(f'== {name} ' + ' '.join(map(str, arguments)) if args.list else f'== {name}', flush=True)
        if not args.list:
            subprocess.run([sys.executable, str(ROOT / 'tools' / name), *map(str, arguments)], check=True, cwd=ROOT)


if __name__ == '__main__':
    main()
