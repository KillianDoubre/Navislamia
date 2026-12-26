"""Import the official ETC_run_monster_skill.lua as the embedded monster trigger script.

Usage: python tools/import_monster_triggers.py path/to/ETC_run_monster_skill.lua
The server source distribution uses cp949. Comments, the module-name declaration and the duplicated
`monster_id == monster_id ==` comparison are changed, and the monsters of monster_trigger_profiles.lua, which this
script does not know, are looked up first. The result holds official code: never commit it.
"""
import argparse
import pathlib
import re


RECONSTRUCTED = """\tlocal reconstructed = navis_reconstructed_triggers and navis_reconstructed_triggers[monster_id]
\tif reconstructed then
\t\tif reconstructed.alias then
\t\t\tmonster_id = reconstructed.alias
\t\telse
\t\t\tlocal action = reconstructed.actions[trigger_index + 1]
\t\t\tif action then
\t\t\t\tmonster_skill_cast(action.index, monster_handle, action.self and monster_handle or target_handle)
\t\t\tend
\t\t\treturn
\t\tend
\tend"""


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=pathlib.Path)
    parser.add_argument("--encoding", default="cp949")
    args = parser.parse_args()
    script = args.source.read_text(encoding=args.encoding)
    script = re.sub(r"--[^\n]*", "", script)
    script = re.sub(r"function get_module_name\(\).*?end", "", script, count=1, flags=re.S)
    script = script.replace("monster_id == monster_id ==", "monster_id ==")
    script = "\n".join(line.rstrip() for line in script.splitlines() if line.strip())
    lines = script.splitlines()
    first = next(i for i, line in enumerate(lines) if line.strip().startswith("local monster_id"))
    script = "\n".join(lines[:first + 1] + [RECONSTRUCTED] + lines[first + 1:])
    output = pathlib.Path(__file__).resolve().parent.parent / "Game/Scripting/Scripts/monster_triggers.lua"
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text("-- Official ETC_run_monster_skill.lua; comments removed, duplicate comparison corrected.\n"
                      + script + "\n", encoding="utf-8")
    print(f"{output.name}: {len(script.splitlines())} lines")


if __name__ == "__main__":
    main()
