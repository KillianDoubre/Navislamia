"""Export the Epic 7.3 client's state-to-icon table from db_tenacity.rdb.

Official client reference: STenacityDB::Load / GetIconName (STenacityDB.cpp) reads db_tenacity.rdb
(128-byte header, uint32 count, 552-byte StateInfoEx records: state_id at +0, name_id at +4,
tooltip_id at +8, icon_id at +240, icon_file_name[256] at +244). A state absent from this table
(such as Epic 9.4 state 41102536) has no icon on the 7.3 client and renders invisibly.

Usage:
    python tools/export_client_state_icons.py <extracted client73 dir>
"""
import json
import pathlib
import sys

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent))
import client73_ids  # noqa: E402

ROOT = pathlib.Path(__file__).resolve().parent.parent
OUT = ROOT / "Game" / "Services" / "Stats" / "client-state-icons.73.json"


def main():
    if len(sys.argv) < 2:
        raise SystemExit("Usage: python tools/export_client_state_icons.py <extracted client73 dir>")
    icons = client73_ids.state_icons(sys.argv[1])
    payload = [
        {
            "stateId": sid,
            "nameId": name_id,
            "tooltipId": tooltip_id,
            "iconId": icon_id,
            "iconFileName": icon_name,
        }
        for sid, (name_id, tooltip_id, icon_id, icon_name) in sorted(icons.items())
    ]
    OUT.write_text(json.dumps(payload, separators=(",", ":")) + "\n", encoding="utf-8")
    print(f"Exported {len(payload)} client 7.3 state icons to {OUT}")


if __name__ == "__main__":
    main()
