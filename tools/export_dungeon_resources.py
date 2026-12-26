"""Build the runtime dungeon catalogue from the exported Arcadia tables.

Besides the access tables it carries what the instance scenarios need:
each respawn row's respawn_group, the props an instance poses on its layer at creation
(InstanceDungeonHealingPropResource — the exit gates of Vulcanus), the FieldPropResource rows of those props and of the
floor gates the scenario poses (126024-126027), and Vulcanus' room rewards, read from vulcanus_clear_reward in the Epic 7
ETC_dungeon_prop.lua (--lua).
"""
import argparse
import csv
import json
import re
from pathlib import Path

from lua_functions import read_source

ROOT = Path(__file__).resolve().parents[1]
# The reference scripts stand beside the repository.
SOURCES = ROOT.parent
DEFAULT_LUA = SOURCES / 'Epic 7 Part 4/trunk/ETC_dungeon_prop.lua'
DEFAULT_SERVER_INIT_LUA = SOURCES / 'Rappelz/Rappelz/program/server/GameServer/Resource/Script/server_init.lua'
DEFAULT_RANDOM_RESPAWN_LUA = SOURCES / 'Rappelz/Rappelz/program/server/GameServer/Resource/Script/random_respawn.lua'

# The gates vulcanus_check_respawn_group_clear poses when a room is cleared (floors 1, 2, 3 and the boss room).
VULCANUS_GATES = [126024, 126025, 126026, 126027]


def rows(table):
    with (ROOT / f'data/sqlserver/Arcadia/{table}.csv').open(encoding='utf-8-sig', newline='') as source:
        return list(csv.DictReader(source))


def field_props():
    # The Epic 7 FieldPropResource wins over the 9.4 one, as in tools/import_epic7.py.
    path = ROOT / 'data/epic7/FieldPropResource.csv'
    if not path.exists():
        path = ROOT / 'data/sqlserver/Arcadia/FieldPropResource.csv'
    with path.open(encoding='utf-8-sig', newline='') as source:
        return {row['id']: row for row in csv.DictReader(source)}


def tactical_positions(cells):
    """The posts a siege is fought for: TacticalPositionResource, plus those of a dungeon the table leaves out but whose
    `casting_tactical_position( dungeon, post )` props stand in the world (120700), read at the prop's place."""
    result = [{'DungeonId': int(r['dungeon_id']), 'Id': int(r['tactical_pos_id']), 'X': int(float(r['tactical_pos_x'])),
               'Y': int(float(r['tactical_pos_y'])), 'PropId': int(r['prop_id'])} for r in rows('TacticalPositionResource')]
    known = {(p['DungeonId'], p['Id']) for p in result}
    catalog = json.loads((ROOT / 'DevConsole/field-props.73.json').read_text(encoding='utf-8'))['FieldPropCatalog']
    places = {}
    for spawn in catalog['Spawns']:
        places.setdefault(spawn['PropId'], spawn)
    for template in catalog['Templates']:
        match = re.fullmatch(r'\s*casting_tactical_position\(\s*(\d+)\s*,\s*(\d+)\s*\)\s*', template['Script'] or '')
        if not match or (int(match[1]), int(match[2])) in known or template['Id'] not in places:
            continue
        place = places[template['Id']]
        cell = cells[int(match[1])] if int(match[1]) in cells else None
        if cell != (int(place['X']) // 16128, int(place['Y']) // 16128):
            continue  # a prop of another dungeon carrying a copied script (110151, 110152)
        result.append({'DungeonId': int(match[1]), 'Id': int(match[2]), 'X': int(place['X']), 'Y': int(place['Y']),
                       'PropId': template['Id']})
    return sorted((p for p in result if p['DungeonId'] in cells), key=lambda p: (p['DungeonId'], p['Id']))


def guardians(path, dungeons):
    """`guardian_spawn` of server_init.lua: the monsters holding each post (0 is the core), and the environmental ones that
    come back by themselves during a siege."""
    text = read_source(path)
    result = []
    for name, arguments in re.findall(r'\b(respawn_guardian|respawn_environmental_guardian)\(([^)]*)\)', text):
        dungeon, post, interval, x, y, monster, count, _ = (int(a) for a in arguments.split(','))
        if dungeon in dungeons:
            result.append({'DungeonId': dungeon, 'Position': post, 'X': x, 'Y': y, 'MonsterId': monster, 'Count': count,
                           'IntervalTicks': interval, 'Environmental': name == 'respawn_environmental_guardian'})
    return result


def monster_names():
    path = ROOT / 'data/epic7/MonsterResource.csv'
    if not path.exists():
        path = ROOT / 'data/sqlserver/Arcadia/MonsterResource.csv'
    with path.open(encoding='utf-8-sig', newline='') as source:
        return {int(r['id']): int(r['name_id']) for r in csv.DictReader(source)}


def death_props():
    """MonsterResource.script_on_dead `add_field_prop(prop, seconds, #@pos_x@#, #@pos_y@#, #@pos_layer@#, z, rx, ry, rz,
    sx, sy, sz)`: the key monsters whose death opens a secret dungeon's portal where they fell (SCRIPT_AddFieldProp)."""
    path = ROOT / 'data/epic7/MonsterResource.csv'
    if not path.exists():
        path = ROOT / 'data/sqlserver/Arcadia/MonsterResource.csv'
    with path.open(encoding='utf-8-sig', newline='') as source:
        monsters = list(csv.DictReader(source))
    result = []
    for row in monsters:
        match = re.fullmatch(r'\s*add_field_prop\s*\((.*)\)\s*', row['script_on_dead'] or '')
        if not match:
            continue
        args = [a.strip() for a in match[1].split(',')]
        if len(args) < 5 or args[2:5] != ['#@pos_x@#', '#@pos_y@#', '#@pos_layer@#']:
            raise SystemExit(f'monster {row["id"]}: unexpected add_field_prop {row["script_on_dead"]}')
        number = lambda i, default: float(args[i]) if len(args) > i else default
        result.append({'MonsterId': int(row['id']), 'PropId': int(args[0]), 'Seconds': int(args[1]),
                       'ZOffset': number(5, 0.0), 'RotateX': number(6, 0.0), 'RotateY': number(7, 0.0),
                       'RotateZ': number(8, 0.0), 'ScaleX': number(9, 1.0), 'ScaleY': number(10, 1.0),
                       'ScaleZ': number(11, 1.0)})
    return result


def key_monster_respawns(lua_path, key_monsters):
    """random_respawn.lua: the random respawns whose monster is a key monster (the Carbuncles), with their boxes.
    set_random_respawn(id, interval, area, inc, is_wandering, way_point, prespawn_count, except_raid_siege), interval in
    ar_time ticks; add_random_area(area, left, top, right, bottom); add_random_monster(id, monster, ratio)."""
    source = Path(lua_path).read_bytes().decode('cp949', errors='replace').replace('\0', '')
    respawns, areas, monsters = {}, {}, {}
    for line in source.splitlines():
        code = line.split('--', 1)[0]
        if match := re.search(r'set_random_respawn\s*\(([^)]*)\)', code):
            a = [int(x) for x in match[1].split(',')]
            respawns[a[0]] = {'Interval': a[1], 'Area': a[2], 'Wandering': a[4] == 1, 'Count': a[6]}
        elif match := re.search(r'add_random_area\s*\(([^)]*)\)', code):
            a = [int(x) for x in match[1].split(',')]
            areas.setdefault(a[0], []).append({'Left': min(a[1], a[3]), 'Top': min(a[2], a[4]),
                                               'Right': max(a[1], a[3]), 'Bottom': max(a[2], a[4])})
        elif match := re.search(r'add_random_monster\s*\(([^)]*)\)', code):
            a = [int(x) for x in match[1].split(',')]
            monsters.setdefault(a[0], []).append(a[1])
    result = []
    for respawn_id, respawn in sorted(respawns.items()):
        for monster in monsters.get(respawn_id, []):
            if monster in key_monsters:
                result.append({'Id': respawn_id, 'MonsterId': monster, 'IntervalTicks': respawn['Interval'],
                               'Count': max(1, respawn['Count']), 'Wandering': respawn['Wandering'],
                               'Boxes': areas.get(respawn['Area'], [])})
    return result


def vulcanus_rewards(lua_path):
    """vulcanus_clear_reward: `difficulty == D` then `floor == F` then exp/jp/gold assignments."""
    source = Path(lua_path).read_bytes().decode('cp949', errors='replace').replace('\0', '')
    start = source.index('function vulcanus_clear_reward')
    body = source[start:source.index('\nfunction ', start + 1)]
    rewards, difficulty, floor = [], None, None
    for line in body.splitlines():
        code = line.split('--', 1)[0]
        if match := re.search(r'difficulty\s*==\s*(\d+)', code):
            difficulty = int(match[1])
        if match := re.search(r'floor\s*==\s*(\d+)', code):
            floor = int(match[1])
            rewards.append({'Difficulty': difficulty, 'Floor': floor, 'Exp': 0, 'Jp': 0, 'Gold': 0})
        # The `local exp = 0` declarations come before the first floor and set nothing.
        if rewards and (match := re.search(r'^\s*(exp|jp|gold)\s*=\s*(\d+)', code)):
            rewards[-1][match[1].capitalize()] = int(match[2])
    if not rewards:
        raise SystemExit(f'no vulcanus_clear_reward table in {lua_path}')
    return rewards


def select(table, mapping):
    return [{key: int(row[column]) for key, column in mapping.items()} for row in rows(table)]


DUNGEON_COLUMNS = dict(
    Level='dungeon_level', X='raid_start_pos_x', Y='raid_start_pos_y', SiegeX='siege_start_pos_x',
    SiegeY='siege_start_pos_y', DefenceX='defence_pos_x', DefenceY='defence_pos_y',
    RaidOpen='raid_opening_time', RaidClose='raid_closing_time', SiegeOpen='siege_opening_time',
    SiegeClose='siege_closing_time', CellX='seamless_x', CellY='seamless_y',
    Boss1='boss01_id', Boss2='boss02_id', Connector='connector_id',
    ConnectorX='connector_pos_x', ConnectorY='connector_pos_y', Core='core_id',
    CoreX='core_pos_x', CoreY='core_pos_y', GuildParties='num_party_guild',
    MercenaryParties='num_party_mercenary', RaidParties='num_party_raid')


def epic7_dungeons(dungeons):
    """The siege dungeons are Epic 7's: the 9.4 table names a core and a connector (92x0000, 800001x) that neither the
    7.3 client nor the filtered database has, and moves the regional siege hours. Its instances (dungeon_type 1) have no
    Epic 7 row and stay as they are."""
    path = ROOT / 'data/epic7/DungeonResource.csv'
    if not path.exists():
        return
    with path.open(encoding='utf-8-sig', newline='') as source:
        epic7 = {(int(r['id']), int(r['local_flag'])): r for r in csv.DictReader(source)}
    for dungeon in dungeons:
        row = epic7.get((dungeon['Id'], dungeon['LocalFlag']))
        if row is not None:
            dungeon.update({key: int(row[column]) for key, column in DUNGEON_COLUMNS.items()})


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('--lua', default=DEFAULT_LUA, help='the Epic 7 ETC_dungeon_prop.lua')
    parser.add_argument('--server-init-lua', default=DEFAULT_SERVER_INIT_LUA,
                        help='the official server_init.lua: the siege guardians')
    parser.add_argument('--random-respawn-lua', default=DEFAULT_RANDOM_RESPAWN_LUA,
                        help="the official random_respawn.lua (the Epic 7 dump has none; the 2015 server's)")
    parser.add_argument('--client-monsters', help="the 7.3 client's db_monster.rdb: a respawn of a monster it does "
                        "not know (it would be an invisible monster) is left out")
    args = parser.parse_args()
    data = {
        'Dungeons': select('DungeonResource', dict(Id='id', LocalFlag='local_flag', Kind='dungeon_type', **DUNGEON_COLUMNS)),
        'Instances': select('InstanceDungeonResource', dict(Id='id', LocalFlag='local_flag',
            X='dungeon_x', Y='dungeon_y')),
        'Types': select('InstanceDungeonTypeResource', dict(DungeonId='instance_dungeon_id',
            Type='instance_type_id', MinLevel='min_level', MaxLevel='max_level', ItemId='need_item_id',
            ItemCount='need_item_count')),
        'Respawns': select('InstanceDungeonMonsterRespawnResource', dict(DungeonId='instance_dungeon_id',
            Type='instance_type_id', Left='left', Top='top', Right='right', Bottom='bottom',
            MonsterId='monster_id', Count='count', Period='period', Controlled='is_regen_control',
            Group='respawn_group')),
        'Secrets': [int(r['id']) for r in rows('SecretDungeonResource')],
        'NpcDungeons': {},
        # exit_dungeon, ETC_dungeon_prop.lua; these are outside positions, not the raid start positions.
        'Exits': {str(k): v for k, v in {
            130000: [155817, 103724], 130600: [152309, 102886], 130300: [103210, 100366],
            130500: [99757, 103236], 130400: [132995, 87096], 130700: [130842, 79586],
            130800: [132680, 128030], 130900: [137441, 128115], 121000: [91942, 117103],
            122000: [85752, 118062], 123000: [91998, 124400], 120700: [146015, 135591],
            120292: [132680, 128030], 70192: [103234, 100310]}.items()}
    }
    epic7_dungeons(data['Dungeons'])
    import re
    for npc in rows('NPCResource'):
        match = re.fullmatch(r'NPC_dungeon_siege_manager_contact\(\s*(\d+)\s*\)', npc['contact_script'].split('\0')[0].strip())
        if match:
            data['NpcDungeons'][npc['id']] = int(match[1])
    sieges = {d['Id'] for d in data['Dungeons'] if d['Kind'] == 0}
    names = monster_names()
    for dungeon in data['Dungeons']:
        dungeon['CoreName'] = names.get(dungeon.get('Core', 0), 0)
    data['TacticalPositions'] = tactical_positions({d['Id']: (d['CellX'], d['CellY']) for d in data['Dungeons'] if d['Id'] in sieges})
    data['Guardians'] = guardians(args.server_init_lua, sieges)
    data['DeathProps'] = death_props()
    data['KeyMonsterRespawns'] = key_monster_respawns(args.random_respawn_lua,
                                                      {p['MonsterId'] for p in data['DeathProps']})
    data['InstanceProps'] = [{
        'DungeonId': int(r['instance_dungeon_id']), 'Type': int(r['instance_type_id']), 'PropId': int(r['prop_id']),
        'X': int(float(r['x'])), 'Y': int(float(r['y'])), 'ZOffset': float(r['offset_z']),
        'RotateX': float(r['around_x']), 'RotateY': float(r['around_y']), 'RotateZ': float(r['around_z']),
        'ScaleX': float(r['scale_x']), 'ScaleY': float(r['scale_y']), 'ScaleZ': float(r['scale_z'])}
        for r in rows('InstanceDungeonHealingPropResource')]
    props = field_props()
    used = sorted({p['PropId'] for p in data['InstanceProps']} | set(VULCANUS_GATES)
                  | {p['PropId'] for p in data['DeathProps']})
    data['PropTemplates'] = [{
        'Id': prop_id, 'ActivateSkillId': int(props[str(prop_id)]['activate_id']),
        'Script': props[str(prop_id)]['script_text'].strip(),
        'MinLevel': int(props[str(prop_id)]['limit_min_level']),
        'MaxLevel': int(props[str(prop_id)]['limit_max_level'])} for prop_id in used if str(prop_id) in props]
    data['VulcanusRewards'] = vulcanus_rewards(args.lua)
    # The instance dungeons are the Epic 7 InstanceDungeonResource's (20000 Vulcanus, 30000 Cubric): 40000-43001 and
    # 50000-70000 only exist in the 9.4 export, their monsters are 9.x ones (none of 50000-70000's is known to the 7.3
    # client, a quarter of 40000-43001's), the tile of 50000 is absent from the client and the Vanguards' menu labels
    # leading there are not in its db_string.rdb.
    epic7_instances = ROOT / 'data/epic7/InstanceDungeonResource.csv'
    if epic7_instances.exists():
        with epic7_instances.open(encoding='utf-8-sig', newline='') as source:
            kept = {int(r['id']) for r in csv.DictReader(source)}
        data['Instances'] = [r for r in data['Instances'] if r['Id'] in kept]
        for key in ('Types', 'Respawns', 'InstanceProps'):
            data[key] = [r for r in data[key] if r['DungeonId'] in kept]
    if args.client_monsters:
        import sys
        sys.path.insert(0, str(ROOT / 'tools'))
        import client73_ids
        known = client73_ids.monster_ids(Path(args.client_monsters).parent)
        data['Respawns'] = [r for r in data['Respawns'] if r['MonsterId'] in known]
    target = ROOT / 'Game/Services/Dungeons/dungeon-resources.json'
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_text(json.dumps(data, ensure_ascii=False, separators=(',', ':')) + '\n', encoding='utf-8')
    print(f'{len(data["Dungeons"])} dungeon variants, {len(data["Instances"])} instances, '
          f'{len(data["Types"])} difficulties, {len(data["Respawns"])} respawns')


if __name__ == '__main__':
    main()
