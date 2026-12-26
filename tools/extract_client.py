"""Read-only Epic 7.3 archive extraction, ported from the repository's DataCore.

Uses the checked-in StringCipher tables and the five XOR corrections established
in CLAUDE.md / Export-FieldProps/Program.cs. Never loads or executes client code.
"""
import argparse
import hashlib
import json
from pathlib import Path
import re
import struct

HERE = Path(__file__).resolve().parent
FUNCTIONS = HERE / "Export-FieldProps/DataCore/Functions"


def table(source, name):
    body = re.search(r"\b" + name + r"\s*=\s*new byte\[[^]]*\]\s*\{([^}]+)\}", source, re.S)
    if not body:
        raise ValueError(f"Missing DataCore table: {name}")
    return bytes(int(value, 16) for value in re.findall(r"0[xX]([0-9a-fA-F]{2})", body[1]))


string_source = (FUNCTIONS / "StringCipher.cs").read_text(encoding="utf-8")
last_table = table(string_source, "decryptLastCharTable")
phase_table = table(string_source, "decryptTablePhase2")
key = bytearray(table((FUNCTIONS / "XOR.cs").read_text(encoding="utf-8"), "DefaultKey"))
assert len(key) == 256 and len(phase_table) == 128
for index, value in {40: 0x4A, 80: 0x9D, 87: 0x2D, 163: 0x21, 236: 0xA9}.items():
    key[index] = value
translations = [bytes(value ^ k for value in range(256)) for k in key]


def xor(data):
    result = bytearray(data)
    for index, translation in enumerate(translations):
        result[index::256] = result[index::256].translate(translation)
    return bytes(result)


def decode(encoded):
    reduced = bytearray(encoded[1:-1])
    one, two = int(0.33 * len(reduced)), int(0.66 * len(reduced))
    val1, val2 = reduced[two], reduced[one]
    reduced[two], reduced[one] = reduced[0], reduced[1]
    reduced[0], reduced[1] = val1, val2
    loops = last_table[encoded[-1]]
    for index, value in enumerate(reduced):
        for _ in range(loops):
            value = phase_table[value] or 0xFF
        reduced[index] = value
        loops = (loops + 17 * value) % 32 + 1
    return reduced.decode("ascii")


def data_id(encoded):
    checksum = 0
    for value in encoded:
        checksum = (checksum * 31 + (value + 32 if 65 <= value <= 90 else value)) & 0xFFFFFFFF
    signed = checksum if checksum < 0x80000000 else checksum - 0x100000000
    return (abs(signed) & 7) + 1


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("client", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    client, output = args.client.resolve(), args.output.resolve()
    if output == client or client in output.parents:
        raise ValueError("Extraction must not write into the source client")
    index_path = client / "data.000"
    raw_index = index_path.read_bytes()
    index = xor(raw_index)
    entries, pos = [], 0
    while pos < len(index):
        length = index[pos]
        if length < 4 or pos + length + 9 > len(index):
            raise ValueError(f"Invalid archive index at {pos}")
        encoded = index[pos + 1:pos + 1 + length]
        offset, size = struct.unpack_from("<ii", index, pos + 1 + length)
        name = decode(encoded)
        if offset < 0 or size < 0:
            raise ValueError(f"Invalid offset/size for {name}")
        entries.append({"name": name, "data_id": data_id(encoded), "offset": offset, "size": size})
        pos += length + 9

    def read(entry):
        path = client / f"data.00{entry['data_id']}"
        if entry["offset"] + entry["size"] > path.stat().st_size:
            raise ValueError(f"Archive bounds exceeded: {entry['name']}")
        with path.open("rb") as stream:
            stream.seek(entry["offset"])
            data = stream.read(entry["size"])
        if len(data) != entry["size"]:
            raise ValueError(f"Truncated archive entry: {entry['name']}")
        return xor(data)

    terrain = next(entry for entry in entries if entry["name"].lower() == "terrainseamlessworld.cfg")
    # Match Encoding.ASCII.GetString in the existing exporter: comments can
    # contain non-ASCII bytes, while the numeric map settings remain ASCII.
    terrain_text = read(terrain).decode("ascii", errors="replace")
    if not re.search(r"TILE_LENGTH\s*=\s*42\b", terrain_text):
        raise ValueError("The corrected client key did not recover TILE_LENGTH=42")
    selected = sorted((e for e in entries if re.fullmatch(r"db_[\w.-]+\.rdb", e["name"], re.I)), key=lambda e: e["name"])
    if not selected:
        raise ValueError("No db_*.rdb files found")
    if len({e["name"].lower() for e in selected}) != len(selected):
        raise ValueError("Duplicate archive database names require manual resolution")
    output.mkdir(parents=True, exist_ok=True)
    manifest = {"source_index_sha256": hashlib.sha256(raw_index).hexdigest(),
                "archive_entries": len(entries), "xor_overrides": {str(i): key[i] for i in [40, 80, 87, 163, 236]},
                "key_validation": "terrainseamlessworld.cfg: TILE_LENGTH=42", "files": []}
    for entry in selected:
        data = read(entry)
        if entry["name"].lower() == "db_monster.rdb":
            if len(data) < 132 or (len(data) - 132) % 540:
                raise ValueError("db_monster.rdb fails the established 132 + N*540 format")
            manifest["monster_records"] = (len(data) - 132) // 540
        (output / entry["name"]).write_bytes(data)
        manifest["files"].append({**entry, "sha256": hashlib.sha256(data).hexdigest()})
    (output / "extraction-manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    print(json.dumps({"entries": len(entries), "rdb_files": len(selected),
                      "bytes": sum(e["size"] for e in selected), "monster_records": manifest.get("monster_records")}))


if __name__ == "__main__":
    main()
