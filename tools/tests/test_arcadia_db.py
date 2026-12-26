import json
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import arcadia_db


class SettingsTests(unittest.TestCase):
    def read(self, files, environment):
        with tempfile.TemporaryDirectory() as folder:
            (Path(folder) / "DevConsole").mkdir()
            for name, database in files.items():
                (Path(folder) / "DevConsole" / name).write_text(json.dumps({"Database": database}), encoding="utf-8")
            with patch.object(arcadia_db, "ROOT", Path(folder)), patch.dict(os.environ, environment, clear=True):
                return arcadia_db.settings()

    def test_the_last_source_wins_as_in_the_server(self):
        config = self.read({"appsettings.json": {"DataSource": "a", "Port": 1, "User": "u"},
                            "appsettings.Dev.json": {"Port": 2}, "appsettings.Prod.json": {"Port": 9}},
                           {"Database__DataSource": "c"})
        self.assertEqual({"datasource": "c", "port": 2, "user": "u"}, config)
        self.assertEqual(9, self.read({"appsettings.Prod.json": {"Port": 9}}, {"DOTNET_ENVIRONMENT": "Prod"})["port"])

    def test_the_catalogue_is_the_one_of_the_server_not_the_initial_one(self):
        self.assertEqual("Arcadia", arcadia_db.catalog(arcadia_db.ARCADIA, {"initialcatalog": "arcadia"}))
        self.assertEqual("ArcadiaX5", arcadia_db.catalog(arcadia_db.ARCADIA, {"arcadiacatalog": "ArcadiaX5"}))
        self.assertEqual("Second", arcadia_db.catalog(arcadia_db.TELECASTER, {"telecastercatalog": "Second"}))


@unittest.skipUnless(os.environ.get("NAVISLAMIA_TOOLS_TEST_DATABASE"),
                     "Requires a disposable database: NAVISLAMIA_TOOLS_TEST_DATABASE and the Database__* variables")
class TransactionTests(unittest.TestCase):
    def setUp(self):
        self.enterContext(patch.dict(os.environ, {"Database__ArcadiaCatalog": os.environ["NAVISLAMIA_TOOLS_TEST_DATABASE"]}))
        arcadia_db.query("Arcadia", 'drop table if exists "T"; create table "T" ("Id" int, "Name" text);')

    def names(self):
        return arcadia_db.query("Arcadia", 'select "Name" from "T" order by 1')

    def test_everything_or_nothing(self):
        with arcadia_db.transaction("Arcadia") as run:
            run("insert into \"T\" values (1, 'été')")
            self.assertEqual([["été"]], self.names(), "read in the transaction")
            with arcadia_db.transaction("Arcadia") as inner:
                inner("insert into \"T\" values (2, 'nested')")
        self.assertEqual([["nested"], ["été"]], sorted(self.names()))

        with self.assertRaisesRegex(RuntimeError, "Missing"):
            with arcadia_db.transaction("Arcadia") as run:
                run('delete from "T"')
                run('select * from "Missing"')
        self.assertEqual(2, len(self.names()), "the deletion went with the error")

        with self.assertRaises(ValueError):
            with arcadia_db.transaction("Arcadia") as run:
                run('delete from "T"')
                raise ValueError("a refusal of the tool itself")
        self.assertEqual(2, len(self.names()))


if __name__ == "__main__":
    unittest.main()
