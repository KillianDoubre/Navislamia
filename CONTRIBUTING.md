# Contributing to Navislamia

Bug reports, fixes and new tests are all welcome.

## Reporting a bug

[Open an issue](https://github.com/KillianDoubre/Navislamia/issues) and say:

- what you did, what you expected and what happened;
- your system, and the version or commit of the server;
- whether your server was built with the [official scripts](README.md#official-scripts): without them, some NPCs, guild creation and the
  spells of monsters are missing, and that is not a bug;
- the matching lines of `DevConsole/Logs`, and a screenshot when something displays wrongly.

Remove account names, addresses and passwords first.

If a bug lets a player cheat, crash a server or reach another account, do not publish the details. Open an issue that only says you found a
security problem, and the maintainer will tell you where to write.

## Proposing a change

1. For a large change, open an issue first, so that nobody works for nothing.
2. Fork the repository and create a branch from `master`.
3. Install the project with the [setup](README.md#quick-start).
4. Read [`CLAUDE.md`](CLAUDE.md): it gathers the rules and the pitfalls of the code. The `docs/` folder it mentions is not published.
5. Make the change, with its tests.
6. Open a pull request that says what changes for the player or the server owner, and how you checked it.

```bash
dotnet build Navislamia.sln -c Release
dotnet test Tests/Tests.csproj -c Release --no-build
```

GitHub runs the same build and tests on your pull request, and refuses warnings. The [end-to-end scenarios](README.md#tests) run on
Windows: run those of the system you changed if you can, or say that you could not.

## Rules

- **Never add official code.** No C++ or Lua from Gala Lab, no file of its sources (`.rdu`, `.pdb`), whole or in part, in a commit, an issue
  or a pull request. Such a contribution is closed.
- **Never commit** an `appsettings.json`, a password, a database dump or a data pack.
- Say where a rule of the game comes from: the packet reference, a capture, what the 7.3 client does. Do not guess.
- Code and comments are in English. A comment says why, not what.
- Change the exporter in `tools/`, not the `*.73.json` file it writes.
- Code written with an AI assistant is welcome. You are responsible for it: read it, understand it and test it.

## License

Navislamia is under the [GNU Affero General Public License v3.0](LICENSE). By contributing, you agree that your work is published under
the same license, and you confirm that you have the right to give it. [`NOTICE`](NOTICE) lists the authors and the works this project
relies on.
