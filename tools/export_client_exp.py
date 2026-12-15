"""Exports the 7.3 client's own experience and job-level tables (db_exp.rdb).

db_exp.rdb: the usual 128-byte header and u32 count, then 300 records of 24 bytes — the cumulative experience that
leaves a level (int64), then the JP a job level costs at each job depth, jp_0..jp_3 (int32), indexed by the level.
Measured against Arcadia's LevelResources (9.4): the experience is the same up to level 172 and differs from 173 on;
the job-level costs are the same except the master class from JLv 50 to 59, which the 7.3 client prices 0 (the tier
ends at JLv 50 there, at 60 in 9.4). docs/plan-contenu-73.md, lot 3.

Writes DevConsole/level-curve.73.json and DevConsole/job-level-costs.73.json, read at startup.

    python tools/export_client_exp.py <extracted db_*.rdb folder>
"""
import json
import pathlib
import struct
import sys

ROOT = pathlib.Path(__file__).resolve().parents[1]
RECORD = 24


def main():
    data = (pathlib.Path(sys.argv[1]) / "db_exp.rdb").read_bytes()
    count = struct.unpack_from("<I", data, 128)[0]
    if len(data) != 132 + count * RECORD:
        raise SystemExit(f"db_exp.rdb: {len(data)} bytes is not 132 + {count} x {RECORD}")

    exp = [0] * (count + 1)
    depths = [[0] * (count + 1) for _ in range(4)]
    for index in range(count):
        values = struct.unpack_from("<qiiii", data, 132 + index * RECORD)
        level = index + 1
        exp[level] = values[0]
        for depth in range(4):
            depths[depth][level] = values[1 + depth]

    source = "7.3 client db_exp.rdb (tools/export_client_exp.py)"
    (ROOT / "DevConsole/level-curve.73.json").write_text(json.dumps(
        {"Source": source + "; index = level, value = the cumulative experience that leaves it",
         "LevelCurve": {"Exp": exp}}, separators=(",", ":")) + "\n", encoding="utf-8")
    (ROOT / "DevConsole/job-level-costs.73.json").write_text(json.dumps(
        {"Source": source + "; index = current job level, 0 once the tier is capped",
         "JobLevelCosts": {"Depths": depths}}, separators=(",", ":")) + "\n", encoding="utf-8")
    caps = [next((lvl for lvl in range(1, count + 1) if depths[d][lvl] == 0), count) for d in range(4)]
    print(f"{count} levels; job-level tiers end at JLv {caps}")


if __name__ == "__main__":
    main()
