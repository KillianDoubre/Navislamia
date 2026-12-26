"""Export the Lua functions that EventAreaResource.rdu names, with everything they call.

Usage: python tools/export_event_areas.py TABLE.rdu SCRIPT_DIRECTORY
The available oldest table is Epic 8 Part 2; prefer Epic 7 Part 4 Lua, then supply
the matching Epic 8 directory as a third argument for functions absent in Epic 7.
The table itself is a migration of Arcadia (EventAreaResources.sql), already applied: it is not generated again.
"""
import csv
import json
import sys
from pathlib import Path

from lua_functions import calls, closure, read_functions
from rdu import RduTable

root = Path(__file__).resolve().parents[1]
table = RduTable(sys.argv[1])
functions = {}
# Earlier directories have priority.
for directory in reversed(sys.argv[2:]):
    for file in sorted(Path(directory).glob('*.lua')):
        functions.update(read_functions(file))
rows = [dict(zip((c.name for c in table.columns), row)) for row in table.rows]
handlers = [row[c].strip() for row in rows for c in ('script_enter_text', 'script_leave_text') if row[c].strip() not in ('', '0')]
entries = {call for body in handlers for call in calls(body)}
selected = closure(functions, entries)
missing = sorted(entries - functions.keys())
if missing:
    print(f'Entry functions absent from supplied official scripts: {missing}')
target = root / 'Game/Scripting/Scripts/event_area_functions.json'
target.write_text(json.dumps({name: functions[name] for name in sorted(selected)}, ensure_ascii=True, indent=2) + '\n', encoding='utf-8')
# The table itself, which import_epic7.py reads.
with (root / 'data/epic7/EventAreaResource.csv').open('w', newline='', encoding='utf-8') as output:
    writer = csv.writer(output)
    writer.writerow([c.name for c in table.columns])
    writer.writerows(table.rows)
print(f'{len(rows)} areas, {len(selected)} Lua functions. Source: {table.path.name}')
