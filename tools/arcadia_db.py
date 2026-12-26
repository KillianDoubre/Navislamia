"""How the data tools reach the server's databases: the server's own settings, one place.

The settings are read as the server reads them: DevConsole/appsettings.json, then appsettings.<environment>.json, then the
Database__* variables. The password is never printed. psql is NAVIS_PSQL, else the one of the PATH, of .runtime (setup) or
of the newest PostgreSQL installed.

    rows = query(ARCADIA, 'select "Id" from "ItemResources"')     # one statement, its own connection
    with transaction(ARCADIA) as run:                             # one connection, all or nothing
        run("update ...")
        query(ARCADIA, "...")                                     # sees what the transaction wrote
"""
import contextlib
import json
import os
import pathlib
import re
import shutil
import subprocess
import sys
import tempfile
import uuid

ROOT = pathlib.Path(__file__).resolve().parent.parent
ARCADIA, TELECASTER = "Arcadia", "Telecaster"

_open = {}


def settings():
    config = {}
    folder = ROOT / "DevConsole"
    environment = os.environ.get("DOTNET_ENVIRONMENT") or "Dev"
    for name in ("appsettings.json", f"appsettings.{environment}.json"):
        if (folder / name).exists():
            config.update(json.loads((folder / name).read_text(encoding="utf-8-sig")).get("Database", {}))
    prefix = "database__"
    config.update({key[len(prefix):]: value for key, value in os.environ.items() if key.lower().startswith(prefix)})
    return {key.lower(): value for key, value in config.items()}


def catalog(database, config=None):
    """The name of the database: InitialCatalog is not what the server connects to."""
    return (config or settings()).get(f"{database.lower()}catalog") or database


def psql_program():
    name = "psql.exe" if sys.platform == "win32" else "psql"
    named = os.environ.get("NAVIS_PSQL") or shutil.which("psql")
    if named:
        return named
    installed = sorted((ROOT / ".runtime").glob(f"**/bin/{name}"))
    installed += sorted(pathlib.Path(r"C:\Program Files\PostgreSQL").glob(f"*/bin/{name}"),
                        key=lambda path: int(re.sub(r"\D", "", path.parts[-3]) or 0), reverse=True)
    if not installed:
        raise SystemExit("psql not found: put it on the PATH or name it in NAVIS_PSQL")
    return str(installed[0])


def _command(database):
    config = settings()
    arguments = [psql_program(), "-X", "-h", str(config.get("datasource", "localhost")), "-p", str(config.get("port", 5432)),
                 "-U", str(config["user"]), "-d", catalog(database, config), "-q", "-A", "-t", "-F", "\t",
                 "-v", "ON_ERROR_STOP=1"]
    return arguments, {**os.environ, "PGPASSWORD": str(config["password"]), "PGCLIENTENCODING": "UTF8"}


class _Session:
    """One psql process fed statement by statement; it stops at the first error."""

    def __init__(self, database):
        arguments, environment = _command(database)
        # A file and not a pipe: nobody reads it while a statement runs.
        self.errors = tempfile.TemporaryFile("w+", encoding="utf-8", errors="replace")
        self.process = subprocess.Popen(arguments, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=self.errors,
                                        env=environment, text=True, encoding="utf-8")

    def run(self, sql):
        marker = f"done-{uuid.uuid4()}"
        rows = []
        try:
            self.process.stdin.write(f"{sql}\n;\n\\echo {marker}\n")
            self.process.stdin.flush()
        except OSError:
            pass  # psql is gone: its message is read below
        for line in self.process.stdout:
            if line.rstrip("\r\n") == marker:
                return rows
            if line.strip():
                rows.append(line.rstrip("\r\n").split("\t"))
        self.process.wait()
        self.errors.seek(0)
        raise RuntimeError(f"psql failed:\n{self.errors.read()}")

    def close(self):
        with contextlib.suppress(OSError):
            self.process.stdin.close()
        self.process.wait()
        self.process.stdout.close()
        self.errors.close()


def query(database, sql):
    """The rows of one or several statements, as text; in the transaction open on that database, if there is one."""
    if database in _open:
        return _open[database].run(sql)
    session = _Session(database)
    try:
        return session.run(sql)
    finally:
        session.close()


@contextlib.contextmanager
def transaction(database):
    """Commits at the end, writes nothing if anything fails. Inside another one, it is part of it."""
    if database in _open:
        yield _open[database].run
        return
    session = _open[database] = _Session(database)
    try:
        session.run("begin")
        yield session.run
        session.run("commit")
    finally:
        # Closing the connection of an unfinished transaction rolls it back.
        del _open[database]
        session.close()
