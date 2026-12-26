import struct
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tools"))
import client73_ids
import export_progression_resources as export


def condition(title, type_id, group=1, achieve=True):
    return {'TitleId': title, 'Group': group, 'TypeId': type_id, 'Count': 1, 'Achieve': achieve}


class StringTextTests(unittest.TestCase):
    def test_texts_are_read_by_code(self):
        def record(code, text):
            return struct.pack("<II", 2, len(text) + 1) + b"n\0" + text + b"\0" + struct.pack("<6i", code, 0, 0, 0, 0, 0)

        payload = bytes(128) + struct.pack("<I", 2) + record(500000069, b"Millionaire") + record(7, b"Other")
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "db_string.rdb"
            path.write_bytes(payload)
            self.assertEqual({500000069: "Millionaire", 7: "Other"}, client73_ids.string_texts(path))
            self.assertEqual({500000069, 7}, client73_ids.string_ids(path))


class TitlePruneTests(unittest.TestCase):
    KNOWN = {'QuestResources': {1032}, 'MonsterResources': {145010}, 'ItemResources': set(),
             'SkillResources': set(), 'SummonResources': set(), 'NpcResources': set()}
    TYPES = {
        4002001: {'Id': 4002001, 'Category': 4002, 'Values': [1032, 0, 0]},     # a 7.3 quest
        4002099: {'Id': 4002099, 'Category': 4002, 'Values': [9999, 0, 0]},     # a 9.4 quest
        1001001: {'Id': 1001001, 'Category': 1001, 'Values': [145010, 0, 0]},   # a 7.3 monster
        9002001: {'Id': 9002001, 'Category': 0, 'Values': [8095, 0, 0]},        # script driven: never judged absent
        8001010: {'Id': 8001010, 'Category': 8001, 'Values': [10, 0, 0]},       # owns title 10
    }

    def removed(self, titles, conditions):
        return export.titles_out_of_reach(titles, self.TYPES, conditions, self.KNOWN)

    def test_a_title_whose_only_group_needs_a_missing_quest_goes(self):
        self.assertEqual({10}, self.removed({10}, [condition(10, 4002099)]))

    def test_another_group_that_can_be_met_keeps_it(self):
        conditions = [condition(10, 4002099, group=1), condition(10, 1001001, group=2)]
        self.assertEqual(set(), self.removed({10}, conditions))

    def test_an_open_condition_out_of_reach_is_enough_to_remove_it(self):
        conditions = [condition(10, 4002099, achieve=False), condition(10, 1001001)]
        self.assertEqual({10}, self.removed({10}, conditions))

    def test_a_title_needing_a_removed_title_goes_too(self):
        conditions = [condition(10, 4002099), condition(11, 8001010)]
        self.assertEqual({10, 11}, self.removed({10, 11}, conditions))

    def test_unwired_or_condition_free_titles_stay(self):
        self.assertEqual(set(), self.removed({10, 12}, [condition(10, 9002001), condition(10, 4002001)]))

    def test_only_the_types_of_removed_titles_go(self):
        # 4002099 served the removed title alone; 1001001 a kept one too; the others serve no title and stay.
        conditions = [condition(10, 4002099), condition(10, 1001001, group=2), condition(11, 1001001)]
        kept = export.types_kept(list(self.TYPES.values()), conditions, {10})
        self.assertEqual({1001001, 4002001, 9002001, 8001010}, {t["Id"] for t in kept})


if __name__ == "__main__":
    unittest.main()
