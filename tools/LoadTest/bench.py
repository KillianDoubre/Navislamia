"""Compares variants of the server under the load test, several passes each, alternated.

    python tools/LoadTest/bench.py --variant base=HEAD
    python tools/LoadTest/bench.py --variant base=HEAD --variant new=tree --passes 5
    python tools/LoadTest/bench.py --variant on=HEAD --variant off=HEAD,DOTNET_TieredPGO=0
    python tools/LoadTest/bench.py --variant light=HEAD --variant full=HEAD,--bag=200 --same-bots
    python tools/LoadTest/bench.py --variant jit=HEAD --variant r2r=HEAD,-p:PublishReadyToRun=true --scenarios cold,warm --stages 100 -- --hold 10 --no-actions
    python tools/LoadTest/bench.py --variant base=HEAD --variant new=tree --scenarios entry --stages 32 --population 20000

A variant is a name, a git ref ("tree" = the working tree as it stands), environment variables of the game server and
MSBuild properties (-p:Name=value) and options of the bots for that variant alone (--bag=200); PublishReadyToRun publishes the servers instead of building them. The scenarios are
the load test's presets, and "cold" and "warm": the crowd twice, right after the servers start then once they are warm.
"entry" is the loading of characters, three presets in a row: entry-bare, entry-worn (a full equipment) and entry-heavy (that
and some 500 items). --population gives the database the characters of a server that has lived, without which every table
fits in one page and no index shows; --postgres-option shared_buffers=2GB changes a setting of the private PostgreSQL.
Each one is copied and built under data/loadtest, so a run never touches the working tree nor the servers' ports, and
owns its databases in a private PostgreSQL whose Arcadia comes from the last backup. The bots are always built from the
working tree's tools/LoadTest: the same ones play against every variant.

One pass of a variant = its servers started, each scenario once, its servers stopped. The order of the variants is
reversed at every pass. --same-bots gives every pass the same characters. Only the processes started here are stopped.
"""
import argparse, concurrent.futures, datetime, glob, json, os, shutil, socket, statistics, subprocess, sys, tarfile, io, time

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
FOLDER = os.path.join(ROOT, "data", "loadtest")
PG_PORT, AUTH, AUTH_GAME, AUTH_UPLOAD, GAME, SHOP = 55433, 24600, 24601, 24602, 24615, 24680
NO_WINDOW = 0x08000000


def run(command, **options):
    done = subprocess.run(command, capture_output=True, text=True, encoding="utf-8", errors="replace", **options)
    if done.returncode:
        sys.exit(f"{command[0]} failed ({done.returncode}):\n{(done.stdout + done.stderr)[-3000:]}")
    return done.stdout


def open_port(port):
    with socket.socket() as s:
        s.settimeout(0.3)
        return s.connect_ex(("127.0.0.1", port)) == 0


# ---- database ----

class Postgres:
    def __init__(self, binaries, backup, settings=()):
        self.bin, self.data = binaries, os.path.join(FOLDER, "pg")
        fresh = not os.path.exists(os.path.join(self.data, "PG_VERSION"))
        if fresh:
            run([self.exe("initdb"), "-D", self.data, "-U", "postgres", "-A", "trust", "-E", "UTF8", "--locale=C"])
        self.started = not open_port(PG_PORT)
        if self.started:
            # pg_ctl hands its console handles to the server: no pipe here, or this would wait for it for ever.
            subprocess.run([self.exe("pg_ctl"), "-D", self.data, "-o", " ".join([f"-p {PG_PORT}", "-c max_connections=300", *(f"-c {s}" for s in settings)]), "-w",
                            "-l", os.path.join(FOLDER, "postgres.log"), "start"], check=True,
                           stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, creationflags=NO_WINDOW)
        if not self.exists("arcadia_template"):
            print(f"Restoring {os.path.basename(backup)}…", flush=True)
            self.sql("DROP DATABASE IF EXISTS arcadia_restoring")
            self.sql("CREATE DATABASE arcadia_restoring")
            run([self.exe("pg_restore"), "-h", "127.0.0.1", "-p", str(PG_PORT), "-U", "postgres", "--no-owner",
                 "--no-privileges", "-j", "4", "-d", "arcadia_restoring", backup])
            self.sql("ALTER DATABASE arcadia_restoring RENAME TO arcadia_template")

    def exe(self, name):
        return os.path.join(self.bin, name + ".exe")

    def sql(self, statement, database="postgres"):
        return run([self.exe("psql"), "-h", "127.0.0.1", "-p", str(PG_PORT), "-U", "postgres", "-d", database, "-tAc", statement]).strip()

    def populate(self, database, count):
        """
        The rows of `count` characters who have played for months, but for the ones the tables already hold: skills, quests
        taken and given up, titles, creatures, friends, donations, and forty items each, spread over the table as drops are.
        """
        if int(self.sql("SELECT count(*) FROM \"Characters\" WHERE \"AccountName\" LIKE 'crowd%'", database)) >= count:
            return
        began = time.time()
        columns = {}
        for line in self.sql("SELECT table_name, column_name, udt_name, is_nullable FROM information_schema.columns "
                             "WHERE table_schema = 'public' ORDER BY table_name, ordinal_position", database).splitlines():
            table, column, kind, nullable = line.split("|")
            columns.setdefault(table, []).append((column, kind, nullable == "NO"))
        zero = {"int8": "0", "int4": "0", "int2": "0", "bool": "false", "numeric": "0", "float8": "0", "timestamptz": "now()", "text": "''"}

        def insert(table, source, **given):
            chosen = [(c, given.get(c) or zero[kind]) for c, kind, needed in columns[table] if c in given or needed and c != "Id"]
            # The rows are consistent by construction: checking each foreign key would take most of the time.
            self.sql(f"SET session_replication_role = replica; INSERT INTO \"{table}\" (" + ", ".join(f'"{c}"' for c, _ in chosen)
                     + ") SELECT " + ", ".join(v for _, v in chosen) + " FROM " + source, database)
            return int(self.sql(f'SELECT max("Id") FROM "{table}"', database)) if "Id" in (c for c, _, _ in columns[table]) else 0

        gone = "CASE WHEN {} THEN now() END"
        first = insert("Characters", f"generate_series(1, {count}) g", CharacterName="'Crowd'||g", AccountName="'crowd'||g",
                       AccountId="1000000+g", Race="3+g%3", Sex="1+g%2", Position="ARRAY[164335, 49510, 0]", Lv="1+(random()*170)::int", MaxReachedLv="180",
                       PreviousJobs="ARRAY[0,0,0]", JobLvs="ARRAY[10,20,0]", Models="ARRAY[101,205,301,401,501]",
                       BeltItemIds="ARRAY[0,0,0,0,0,0]::bigint[]", SummonSlotItemIds="ARRAY[0,0,0,0,0,0]::bigint[]",
                       ClientInfo="repeat(md5(g::text), 20)", FlagList="ARRAY['rx:150000','ry:70000']",
                       DeletedOn=gone.format("random() < 0.03")) - count
        beasts = insert("Summons", f"generate_series(1, {count * 3}) g", AccountId=f"1000001+g%{count}",
                        CharacterId=f"{first + 1}+(g*7919::bigint)%{count}", CardItemId="-g", Name="'Beast'||g", Lv="50",
                        PreviousLevel="ARRAY[0,0]", PreviousSummonResourceIds="ARRAY[0,0]::bigint[]") - count * 3
        each = lambda n: f"generate_series({first + 1}, {first + count}) c, generate_series(1, {n}) s"
        anyone = f"{first + 1}+floor(random()*{count})::int"
        # As this version of the server writes an item without stone nor option.
        short = self.sql("SELECT 1 FROM pg_indexes WHERE indexname = 'IX_Items_Worn'", database) == "1"
        empty = "NULL" if short else "'{}'"
        jobs = [
            ("Items", f"generate_series(1, {count * 40}) g", dict(
                CharacterId=anyone, ItemResourceId="100000+(random()*random()*8000)::int", Amount="1+(random()*20)::int", Level="1",
                Idx="1+(random()*40)::int", WearInfo="CASE WHEN random() < 0.3 THEN (random()*20)::int ELSE -1 END",
                SocketItemIds="NULL::bigint[]" if short else "ARRAY[0,0,0,0]::bigint[]", RandomOptionTypes=empty + "::integer[]",
                RandomOptionVars=empty + "::integer[]", RandomOptionValues=empty + "::numeric[]", DeletedOn=gone.format("random() < 0.05"))),
            ("CharacterSkills", each(30), dict(CharacterId="c", SkillId="1000+s", Level="1")),
            ("CharacterQuests", each(12), dict(CharacterId="c", Code="1000+s", Value="ARRAY[1,2,0,0,0,0]", Status="ARRAY[1,0,0,0,0,0]",
                                               DeletedOn=gone.format("s > 5"))),
            ("CharacterQuestCompletions", each(60), dict(CharacterId="c", Code="1000+s")),
            ("CharacterTitleStates", f"generate_series({first + 1}, {first + count}) c", dict(
                CharacterId="c", OpenedTitleIds="ARRAY[1,2,3,4,5]", OwnedTitleIds="ARRAY[1,2,3]",
                ConditionIds="ARRAY(SELECT generate_series(1,150))", ConditionCounts="ARRAY(SELECT generate_series(1,150)::bigint)")),
            ("CharacterStates", f"generate_series(1, {count * 4}) g", dict(CharacterId=anyone, StateId="1000+(random()*50)::int")),
            ("CharacterCoolTimes", f"generate_series(1, {count * 6}) g", dict(CharacterId=anyone, Code="1000+(random()*50)::int")),
            ("SummonSkills", f"generate_series({beasts + 1}, {beasts + count * 3}) c, generate_series(1, 8) s",
             dict(SummonId="c", SkillId="45000+s", Level="1")),
            ("CharacterFriends", each(8), dict(OwnerId="c", TargetId=f"{first + 1}+(c*31::bigint+s*7919)%{count}")),
            ("DonationScores", each(2), dict(CharacterId="c", Score="random()*5000",
                                             Period="to_char(now() - (s-1)*interval '1 month', 'YYYYMM')::int")),
        ]
        with concurrent.futures.ThreadPoolExecutor(5) as pool:
            list(pool.map(lambda job: insert(job[0], job[1], **job[2]), jobs))
        self.sql("VACUUM (ANALYZE)", database)
        self.sql("CHECKPOINT", database)
        print(f"{database}: {count} characters added in {time.time() - began:.0f} s", flush=True)

    def exists(self, name):
        return self.sql(f"SELECT 1 FROM pg_database WHERE datname = '{name}'") == "1"

    def stop(self):
        if self.started:
            subprocess.run([self.exe("pg_ctl"), "-D", self.data, "-m", "fast", "-w", "stop"],
                           stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, creationflags=NO_WINDOW)


# ---- variants ----

class Variant:
    def __init__(self, text):
        self.name, _, rest = text.partition("=")
        if not self.name.isalnum() or not rest:
            sys.exit(f"--variant {text}: name=ref[,VARIABLE=value…], the name in letters and digits")
        self.ref, *pairs = rest.split(",")
        self.properties = [pair for pair in pairs if pair.startswith("-p:")]
        self.publish = "-p:PublishReadyToRun=true" in self.properties
        self.bot_options = [part for pair in pairs if pair.startswith("--") for part in pair.split("=", 1)]
        self.environment = dict(pair.split("=", 1) for pair in pairs if not pair.startswith("-"))
        self.folder = os.path.join(FOLDER, "variants", self.name)
        self.source = os.path.join(self.folder, "src")
        self.commit = "working tree" if self.ref == "tree" else \
            run(["git", "rev-parse", self.ref + "^{commit}"], cwd=ROOT).strip()
        self.started = []

    def output(self, project):
        if self.publish and project != "LoadTest":
            return os.path.join(self.folder, "publish", project)
        return os.path.join(self.folder, "bin", "bin", project, "release")

    def build(self, bots):
        built = os.path.join(self.folder, "built.txt")
        done = self.ref != "tree" and os.path.exists(built) and open(built).read() == self.stamp()
        if not done:
            self.extract(built)
        projects = [] if done else ["AuthServer", "DevConsole"]
        if bots:
            tool = os.path.join(self.source, "tools", "LoadTest")
            shutil.rmtree(tool, ignore_errors=True)
            shutil.copytree(os.path.join(ROOT, "tools", "LoadTest"), tool, ignore=shutil.ignore_patterns("bin", "obj"))
            projects.append(os.path.join("tools", "LoadTest"))
        print(f"Building {self.name} ({self.commit[:12]}): {', '.join(projects) or 'already built'}…", flush=True)
        for project in projects:
            published = self.publish and project in ("AuthServer", "DevConsole")
            # A compiler server shared with another build of this machine has already hung one of them.
            run(["dotnet", "publish" if published else "build", os.path.join(self.source, project), "-c", "Release", "-v", "q", "--nologo",
                 "-p:UseSharedCompilation=false", "-nodeReuse:false", "--artifacts-path", os.path.join(self.folder, "bin"),
                 *(self.properties if project in ("AuthServer", "DevConsole") else []),
                 *(["-r", "win-x64", "--no-self-contained", "-o", self.output(project)] if published else [])], cwd=self.source)
        with open(built, "w") as f:
            f.write(self.stamp())

    def stamp(self):
        return " ".join([self.commit, *self.properties])

    def extract(self, built):
        if os.path.exists(built):
            os.remove(built)
        shutil.rmtree(self.source, ignore_errors=True)
        os.makedirs(self.source)
        if self.ref == "tree":
            files = run(["git", "ls-files", "-z", "--cached", "--others", "--exclude-standard"], cwd=ROOT).split("\0")
            for file in filter(None, files):
                if os.path.isfile(os.path.join(ROOT, file)):
                    os.makedirs(os.path.dirname(os.path.join(self.source, file)), exist_ok=True)
                    shutil.copy2(os.path.join(ROOT, file), os.path.join(self.source, file))
        else:
            archive = subprocess.run(["git", "archive", self.commit], cwd=ROOT, capture_output=True, check=True).stdout
            tarfile.open(fileobj=io.BytesIO(archive)).extractall(self.source)
        # What git ignores and the servers need: their settings and the maps' obstacles.
        for project in ("AuthServer", "DevConsole"):
            shutil.copy2(os.path.join(ROOT, project, "appsettings.json"), os.path.join(self.source, project))
        shutil.copytree(os.path.join(ROOT, "DevConsole", "Maps"), os.path.join(self.source, "DevConsole", "Maps"), dirs_exist_ok=True)

    def settings(self):
        """One environment for the two servers and the bots, whose settings have the same names."""
        return {
            "Client__Ip": "127.0.0.1", "Client__Port": AUTH, "Auth__Port": AUTH_GAME, "Upload__Port": AUTH_UPLOAD,
            "Database__Host": "127.0.0.1", "Database__DataSource": "127.0.0.1", "Database__Port": PG_PORT,
            "Database__User": "postgres", "Database__Password": "", "Database__Name": f"auth_{self.name}",
            "Backup__IntervalHours": "0",
            "Database__ArcadiaCatalog": f"arcadia_{self.name}", "Database__TelecasterCatalog": f"telecaster_{self.name}",
            "Network__Auth__Ip": "127.0.0.1", "Network__Auth__Port": AUTH_GAME,
            "Network__Game__Ip": "127.0.0.1", "Network__Game__Port": GAME,
            "Network__Upload__Ip": "127.0.0.1", "Network__Upload__Port": AUTH_UPLOAD,
            "ItemShop__Url": f"http://127.0.0.1:{SHOP}", "Rates__EventStatePath": os.path.join(self.folder, "rate-events.json"),
            "GameRules__WorldEventsPath": os.path.join(self.folder, "world-events.json"),
            "Serilog__MinimumLevel__Default": "Information",
            "Serilog__WriteTo__0__Args__configure__0__Args__restrictedToMinimumLevel": "Fatal",
            "Serilog__WriteTo__0__Args__configure__1__Args__path": os.path.join(self.folder, "game-server.log"),
            "Serilog__WriteTo__0__Args__configure__1__Args__rollingInterval": "Infinite",
            "Serilog__WriteTo__0__Args__configure__1__Args__outputTemplate":
                "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff} {Level:u3} {SourceContext}] {Message:lj} {Exception}{NewLine}",
        }

    def launch(self, project, port, extra=None):
        log = open(os.path.join(self.folder, project + ".out.log"), "w")
        environment = {**os.environ, **{k: str(v) for k, v in self.settings().items()}, **(extra or {})}
        process = subprocess.Popen(["dotnet", os.path.join(self.output(project), project + ".dll")],
                                   cwd=os.path.join(self.source, project), env=environment, stdin=subprocess.DEVNULL,
                                   stdout=log, stderr=subprocess.STDOUT, creationflags=NO_WINDOW)
        self.started.append(process)
        limit = time.time() + 180
        while not open_port(port):
            if process.poll() is not None or time.time() > limit:
                sys.exit(f"{project} of {self.name} did not start: see {log.name}")
            time.sleep(0.2)
        return process

    def start(self, postgres, same_bots=False):
        if not postgres.exists(f"arcadia_{self.name}"):
            postgres.sql(f"CREATE DATABASE arcadia_{self.name} TEMPLATE arcadia_template")
        if same_bots:
            # A bot keeps what it earned: without this a variant that has played more passes meets stronger characters.
            for name in ("auth", "telecaster"):
                postgres.sql(f"DROP DATABASE IF EXISTS {name}_{self.name}")
                postgres.sql(f"CREATE DATABASE {name}_{self.name} TEMPLATE {name}_bots")
        self.launch("AuthServer", AUTH)
        log = os.path.join(self.folder, "game-server.log")
        if os.path.exists(log):
            os.remove(log)
        began = datetime.datetime.now()
        self.game = self.launch("DevConsole", GAME, self.environment)
        time.sleep(3)
        # The port is polled too seldom to time it: the server's own line does, to the millisecond.
        lines = [line for line in open(log, encoding="utf-8", errors="replace") if "Listening for clients" in line]
        self.startup = (datetime.datetime.strptime(lines[-1][1:24], "%Y-%m-%d %H:%M:%S.%f") - began).total_seconds()

    def stop(self):
        for process in reversed(self.started):
            if process.poll() is None:
                process.kill()
                process.wait()
        self.started.clear()


# ---- results ----

def value(stage, path):
    for key in path.split("."):
        stage = stage.get(key) if isinstance(stage, dict) else None
        if stage is None:
            return None
    return stage


MEASURES = [
    ("characters loaded/s", "loading.perSecond", 1), ("items per character", "loading.items", 0),
    ("lobby p50 (ms)", "loading.lobby.p50", 1), ("lobby p99", "loading.lobby.p99", 1),
    ("first answer p50 (ms)", "loading.entry.p50", 1), ("first answer p99", "loading.entry.p99", 1),
    ("whole entry p50 (ms)", "loading.full.p50", 1), ("whole entry p99", "loading.full.p99", 1),
    ("back to the lobby p50 (ms)", "loading.back.p50", 1), ("back to the lobby p99", "loading.back.p99", 1),
    ("server CPU per character (ms)", "loading.cpuMs", 2), ("PostgreSQL CPU per character (ms)", "loading.databaseMs", 2),
    ("CPU (ms/s)", "cpuMsPerSecond", 0), ("PostgreSQL CPU (ms/s)", "databaseMsPerSecond", 0),
    ("frames out/s", "framesOutPerSecond", 0), ("KiB out/s", "kibOutPerSecond", 0), ("walk p50 (ms)", "walk.p50", 2),
    ("walk p99", "walk.p99", 2), ("chat p99", "chat.p99", 2), ("party chat p99", "partyChat.p99", 2),
    ("cast p50", "actions.Cast.latency.p50", 2), ("cast p99", "actions.Cast.latency.p99", 2),
    ("equip p50", "actions.Equip.latency.p50", 2), ("equip p99", "actions.Equip.latency.p99", 2),
    ("use item p50", "actions.UseItem.latency.p50", 2), ("take p50", "actions.Take.latency.p50", 2),
    ("move item p50", "actions.MoveItem.latency.p50", 2), ("move item p99", "actions.MoveItem.latency.p99", 2),
    ("sort bag p50", "actions.SortBag.latency.p50", 2), ("sort bag p99", "actions.SortBag.latency.p99", 2),
    ("trade p50", "actions.Trade.latency.p50", 0),
    ("first swing p99", "firstSwing.p99", 2), ("send delay p99, typical s", "server.send.p99", 2),
    ("send delay p99, worst s", "server.send.worst", 1), ("combat tick p99", "server.combat.p99", 2),
    ("monster-ai tick p99", "server.monster-ai.p99", 2), ("casts tick p99", "server.casts.p99", 2),
    ("allocation (MiB/s)", "allocMbPerSecond", 1), ("GC (% of time)", "gcPercent", 2), ("memory (MB)", "memoryMb", 0),
    ("lock wait (ms/s)", "lockMsPerSecond", 2), ("kills", "kills", 0), ("bots in the world", "inWorld", 0),
    ("other programs (% of the machine)", "othersPercent", 1), ("server start (s)", "startup", 2),
    ("whole stage: walk p99 (ms)", "stage.walk.p99", 1), ("whole stage: walk max", "stage.walk.max", 0),
    ("whole stage: chat max", "stage.chat.max", 0), ("whole stage: world entry p50", "worldEntry.p50", 0),
    ("whole stage: world entry max", "worldEntry.max", 0), ("whole stage: send delay p99, worst s", "stage.sendWorst", 1),
    ("ramp: server CPU (ms)", "stage.rampCpuMs", 0), ("methods compiled since the start", "stage.methodsJitted", 0),
]


def summary(folder, variants, scenarios, passes):
    lines = [f"# Bench — {datetime.datetime.now():%Y-%m-%d %H:%M}", ""]
    for v in variants:
        extra = "".join(f", `{k}={x}`" for k, x in v.environment.items()) + (f", bots `{' '.join(v.bot_options)}`" if v.bot_options else "")
        lines.append(f"- **{v.name}**: `{v.ref}` ({v.commit[:12]}{extra})")
    lines += ["", f"{passes} passes, alternated. Median of the passes, and their range in brackets. "
                  "Measures over the hold only, every bot in the world.", ""]
    for scenario in scenarios:
        results = {v.name: [json.load(open(f, encoding="utf-8")) for f in
                            sorted(glob.glob(os.path.join(folder, f"{v.name}-{scenario}-*.json")))] for v in variants}
        for clients in sorted({s["clients"] for runs in results.values() for r in runs for s in r["stages"]}):
            head = "".join(f" {v.name} |" for v in variants)
            compare = len(variants) > 1
            lines += [f"## {scenario}, {clients} clients", "",
                      f"| Measure |{head}" + (" difference | ranges |" if compare else ""),
                      "|---|" + "---:|" * len(variants) + ("---:|---|" if compare else "")]
            for label, path, digits in MEASURES:
                cells, all_values = [], []
                for v in variants:
                    values = [x for r in results[v.name] for s in r["stages"] if s["clients"] == clients
                              and (x := value(s, path)) is not None]
                    all_values.append(values)
                    cells.append(f"{statistics.median(values):.{digits}f} [{min(values):.{digits}f}–{max(values):.{digits}f}]" if values else "—")
                # Nobody walks while characters load, nor loads while they walk.
                if not any(any(values) for values in all_values):
                    continue
                row = f"| {label} | " + " | ".join(cells) + " |"
                if compare:
                    a, b = all_values[0], all_values[-1]
                    if a and b and statistics.median(a):
                        apart = max(a) < min(b) or max(b) < min(a)
                        row += f" {(statistics.median(b) / statistics.median(a) - 1) * 100:+.0f} % | {'apart' if apart else 'overlap'} |"
                    else:
                        row += " — | — |"
                lines.append(row)
            lines.append("")
    text = "\n".join(lines)
    with open(os.path.join(folder, "summary.md"), "w", encoding="utf-8") as f:
        f.write(text)
    return text


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--variant", action="append", help="name=ref[,VARIABLE=value…]; base=HEAD by default")
    p.add_argument("--passes", type=int, default=5)
    p.add_argument("--scenarios", default="heavy,combat")
    p.add_argument("--stages", default="500")
    p.add_argument("--profile", action="store_true", help="first one more pass that samples the CPU, left out of the medians: it slows the server")
    p.add_argument("--max-others", type=float, default=20,
                   help="a pass where the machine's other programs took more than this percentage is played again, twice at most")
    p.add_argument("--same-bots", action="store_true",
                   help="every pass starts from the first variant's accounts and characters as they are now (it has played once)")
    p.add_argument("--population", type=int, default=0, help="characters of other accounts each database holds, added once")
    p.add_argument("--postgres-option", action="append", default=[], help="name=value, a setting of the private PostgreSQL")
    p.add_argument("--no-build", action="store_true", help="reuse the last build of each variant")
    p.add_argument("--postgres", default=r"C:\Program Files\PostgreSQL\18\bin")
    p.add_argument("--backup", help="an Arcadia dump; the newest of ..\\backups by default")
    p.add_argument("options", nargs="*", help="after --: options of the load test itself, --hold 60 for one")
    o = p.parse_args()
    variants = [Variant(v) for v in o.variant or ["base=HEAD"]]
    scenarios = [s for name in o.scenarios.split(",") for s in (["entry-bare", "entry-worn", "entry-heavy"] if name == "entry" else [name])]
    seeds = [("entry", max(map(int, o.stages.split(","))))] if any(s.startswith("entry") for s in scenarios) else []
    seeds += [("heavy", 500)] if any(not s.startswith("entry") for s in scenarios) else []
    backup = o.backup or max(glob.glob(os.path.join(ROOT, "..", "backups", "Arcadia-*.dump")), default=None)
    busy = [port for port in (AUTH, AUTH_GAME, GAME, SHOP) if open_port(port)]
    if busy:
        sys.exit(f"ports {busy} are taken: another bench is running")
    os.makedirs(FOLDER, exist_ok=True)

    if not o.no_build:
        for i, v in enumerate(variants):
            v.build(bots=i == 0)
    bots = os.path.join(variants[0].output("LoadTest"), "LoadTest.dll")
    folder = os.path.join(FOLDER, "results", f"{datetime.datetime.now():%Y%m%d-%H%M%S}")
    os.makedirs(folder)
    postgres = Postgres(o.postgres, backup, o.postgres_option)
    try:
        if o.same_bots:
            for name in ("auth", "telecaster"):
                postgres.sql(f"DROP DATABASE IF EXISTS {name}_bots")
                postgres.sql(f"CREATE DATABASE {name}_bots TEMPLATE {name}_{variants[0].name}")
        for number in range(0 if o.profile else 1, o.passes + 1):
            for v in variants if number % 2 else reversed(variants):
                try:
                    v.start(postgres, o.same_bots)
                    environment = {**os.environ, **{k: str(x) for k, x in v.settings().items()}}
                    for prefix, count in seeds:
                        if int(postgres.sql(f"SELECT count(*) FROM \"Accounts\" WHERE \"Username\" LIKE '{prefix}___'", f"auth_{v.name}")) < count:
                            password = prefix if prefix == "entry" else "load"
                            run(["dotnet", bots, "seed", "--prefix", prefix, "--password", password, "--count", str(count)], cwd=v.source, env=environment)
                    if o.population:
                        postgres.populate(f"telecaster_{v.name}", o.population)
                    if scenarios[0].startswith("entry"):
                        # The first loads compile the server's code: the first preset would lose a fifth of its speed to the others.
                        run(["dotnet", bots, scenarios[0], "--stages", o.stages, "--warm", "20", "--hold", "1", "--no-profile",
                             "--report", os.path.join(folder, "warm.md")], cwd=v.source, env=environment)
                    for scenario, attempt in ((s, a) for s in scenarios for a in range(3)):
                        name = os.path.join(folder, "profile" if number == 0 else "", f"{v.name}-{scenario}-{number}")
                        if attempt and not os.path.exists(name + ".disturbed"):
                            continue
                        os.makedirs(os.path.dirname(name), exist_ok=True)
                        began = time.time()
                        with open(name + ".log", "w", encoding="utf-8") as log:
                            code = subprocess.run(
                                ["dotnet", bots, "heavy" if scenario in ("cold", "warm") else scenario, "--stages", o.stages, "--server-pid", str(v.game.pid),
                                 "--report", name + ".md", "--json", name + ".json",
                                 "--profile" if number == 0 else "--no-profile", *o.options, *v.bot_options],
                                cwd=v.source, env=environment, stdout=log, stderr=subprocess.STDOUT, creationflags=NO_WINDOW).returncode
                        if code or not os.path.exists(name + ".json"):
                            sys.exit(f"{name}: the load test failed, see its log")
                        played = json.load(open(name + ".json", encoding="utf-8"))
                        last = played["stages"][-1]
                        for stage in played["stages"]:
                            stage["startup"] = v.startup
                        with open(name + ".json", "w", encoding="utf-8") as f:
                            json.dump(played, f, indent=2)
                        # A server starts once: a cold pass cannot be played again. The loading test leaves nothing idle, the
                        # database first: its share of the machine says nothing of the other programs.
                        disturbed = number > 0 and scenario != "cold" and not scenario.startswith("entry") and last["othersPercent"] > o.max_others
                        # The mark asks the next attempt for another go; the last attempt stands whatever it met.
                        if os.path.exists(name + ".disturbed"):
                            os.remove(name + ".disturbed")
                        if disturbed and attempt < 2:
                            open(name + ".disturbed", "w").close()
                        print(f"pass {number}/{o.passes} {v.name} {scenario}: {last['inWorld']}/{last['clients']} in the world, "
                              f"start {v.startup:.1f} s, CPU {last['cpuMsPerSecond']:.0f} ms/s, "
                              + (f"{last['loading']['perSecond']:.0f} characters/s, entry p50 {last['loading']['full']['p50']:.1f} ms, "
                                 if last.get("loading") else f"walk p99 {last['walk']['p99']:.1f} ms, ") +
                              f"others {last['othersPercent']:.1f} %, {time.time() - began:.0f} s"
                              + (" - disturbed" + (", played again" if attempt < 2 else ", kept") if disturbed else ""), flush=True)
                        time.sleep(5)
                finally:
                    v.stop()
    finally:
        postgres.stop()
    print("\n" + summary(folder, variants, scenarios, o.passes))
    print(f"\nReports: {folder}")


if __name__ == "__main__":
    main()
