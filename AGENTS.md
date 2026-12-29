# SIGNALIS on Radical

Read the engine's `AGENTS.md` and `docs/plan.md`, then this port's [README.md](README.md) and [docs/plan.md](docs/plan.md). This is the code-only port for the user's installed PC copy of SIGNALIS.

- Keep the game installation and real saves read-only. Never launch the shipped `SIGNALIS.exe` or run Radical against the shipped unpatched `GameAssembly.dll` (Steam check). Use `python -I port.py run --frames N` (hidden, muted, bounded) with the port's offline `dn2cpp` package. Write generated data, schemas, Rewind output, and logs only under gitignored `work/`.
- Game pack pins, Rewind repair rules, managed compatibility passes, FMOD/Rewired/platform replacements, Vita Cg shaders, controls, and route scripts belong here. Generic engine behaviour belongs in `xob0t/radical`. Cross-reference related PRs.
- Once `dn2cpp` transpiles, run `python -I ../radical/tools/audit_icalls.py --cpp-dir work/recovered/x64-release-dn2cpp/il2cpp/cpp` before playtesting. Keep both Physics3D and NavMesh enabled as in the game pack. Replace/stub third-party middleware (Steamworks, Xbox GDK, PS4 SDK, FMOD Studio, Rewired, DualSense) at the port level first.
- Do not commit game data, binaries, decompiled source, shaders from the game, or SDK files. Write original changes and preserve upstream notices when reusing licensed code.
- Never put local paths, console addresses, host names, or lock paths in tracked files, commits, or PR descriptions. Follow Radical's local config, shared hardware, and lock rules, and read the Radical main checkout's `AGENTS.local.md` before touching Vita hardware, the build host, or their locks.
- Work in a separate worktree on an `<area>/<topic>` branch, run `python -I -m unittest discover -s tests -v` and relevant route checks, and open a PR against `main` with verification and remaining gaps.
