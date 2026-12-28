# PS Vita Native Trophies (`SGNL00001_00`)

SIGNALIS's 13 achievements (Steam app `1262350`, matching the shipped PS4 `PSAchievements` IDs `0..12`) are packaged as a native `SceNpTrophy` set (`SGNL00001_00`: 13 trophies = 1 Platinum + 10 Gold + 2 Silver = 960 pts, Sony `"large"` budget `950–1,050`), wired from `GlobalStats.onAchievement` and `FileBasedPrefs` to Radical's built-in `Radical.Trophy` icalls.

> **WARNING — Local offline use only:** Unsigned homebrew trophy packs (`SGNL00001_00`) are not registered on Sony's servers and must **never** be synced to PlayStation Network.

## Console Prerequisite (`NoTrpDrm`)

- **PS Vita on retail firmware (HENkaku / Ensō):** install [NoTrpDrm](https://github.com/Rinnegatamante/NoTrpDrm) under `*main` in `ur0:tai/config.txt` and reboot. **NoNpDrm is not a substitute** — it does not patch trophy signature checks. Without NoTrpDrm, Radical logs the setup failure and disables trophies cleanly with zero gameplay impact.
- **Vita3K:** accepts unsigned trophy packs directly with no plugin required.
- Pass `RADICAL_TROPHIES=0` to disable native trophies explicitly.

## Trophy ID Lock (`trophies.lock`)

`trophies.lock` pins the permanent `1..12` -> Steam API name (`ACH_1`..`ACH_12`) mapping, grades (`10G/2S/0B = 960 pts`, matching the shipped PS4 grades), and `hidden` (`yes`) flags so cached online builds and `--offline` fallback builds produce byte-identical `TROPCONF.SFM`. **Never renumber shipped IDs** — `SceNpTrophy` indexes unlocks by numeric ID (`0..127`).

| Trophy ID | Internal ID | `FileBasedPrefs` Key | Steam API Name | Grade | Hidden | Unlock Trigger |
|---|---|---|---|---|---|---|
| `0` | `all` | `ach_all` | `ACH_13` | Platinum (`P`) | `no` | All 12 other trophies unlocked (auto-awarded by `SceNpTrophy`) |
| `1` | `pen` | `ach_pen` | `ACH_1` | Silver (`S`) | `yes` | Chapter 1 (`PEN_Wreck` -> `LOV_Reeducation`) |
| `2` | `det` | `ach_det` | `ACH_2` | Gold (`G`) | `yes` | `DET_Detention` (`Alina Vision Smiling 1`) |
| `3` | `med` | `ach_med` | `ACH_3` | Gold (`G`) | `yes` | `MED_Medical` -> `RES_School` (`Adler Intro 2`) |
| `4` | `res` | `ach_res` | `ACH_4` | Gold (`G`) | `yes` | `RES_Residential` (`EXC_EV_2 Chapter Card`) |
| `5` | `lab` | `ach_lab` | `ACH_5` | Gold (`G`) | `yes` | `LAB_Emptiness` (`Short Credits`) |
| `6` | `mem` | `ach_mem` | `ACH_6` | Gold (`G`) | `yes` | `MEM_Gestade` (`Isle of the Dead 3B`) |
| `7` | `end` | `ach_end` | `ACH_7` | Gold (`G`) | `yes` | `EndCredits` (`Full Credits`) |
| `8` | `die` | `ach_die` | `ACH_8` | Silver (`S`) | `yes` | First death (`GameOverHandler`) |
| `9` | `gun` | `ach_gun` | `ACH_9` | Gold (`G`) | `yes` | Einhorn Revolver (`InventoryBase::tryToCombine`) |
| `10` | `rfl` | `ach_rfl` | `ACH_10` | Gold (`G`) | `yes` | Nitro Express Rifle (`LAB_Labyrinth` pickup) |
| `11` | `bad` | `ach_bad` | `ACH_11` | Gold (`G`) | `yes` | 16+ deaths (`Diagnostics::LoadState`) |
| `12` | `hrd` | `ach_hrd` | `ACH_12` | Gold (`G`) | `yes` | Complete on Survival + Classic Inventory (`checkAchievement("end")`) |

- **Content hygiene:** Steam achievement titles, descriptions, global unlock percentages, and icons are fetched on demand into `work/trophies/cache/` (gitignored) and are never committed to git.

## CLI Usage & VPK Integration

`tools/signalis_trophies.py` builds `work/trophies/TROPHY.TRP` on Radical's `tools/web-builder/trp.py` + Pillow:

```powershell
# Default: build + verify work/trophies/TROPHY.TRP
python -I tools/signalis_trophies.py

# 1. Fetch public Steam achievement metadata, percentages, and icons into work/trophies/cache/
python -I tools/signalis_trophies.py fetch

# 2. Build work/trophies/TROPHY.TRP + work/trophies/trophies.tsv (--offline supported)
python -I tools/signalis_trophies.py build

# 3. Verify TRP v2 integrity, SFM/PNG constraints, and Sony psp2pubcmd.exe (when installed)
python -I tools/signalis_trophies.py verify

# Inspect or extract entries from TROPHY.TRP
python -I tools/signalis_trophies.py dump work/trophies/TROPHY.TRP --extract work/trophies/dump
```

- **Icons & blank descriptions:** `ICON0.PNG` (`320×176` RGBA) crops pinned Steam store art from `work/livearea-store/` (`recovered/livearea.json`, procedural obsidian/crimson fallback offline or custom `--icon0 PATH`); `TROP000.PNG` (`240×240` RGBA) resizes Steam's cached `ACH_13` icon (deterministic Pillow Platinum emblem offline); `TROP001..012.PNG` (`240×240` RGBA) resize cached Steam `ACH_1`..`ACH_12` icons (grade-framed placeholders offline). Blank Steam descriptions fall back to the punctuated title (required by `psp2pubcmd`).
- **Automatic VPK packaging (`scripts/vita/build.py`):** automatically builds `work/trophies/TROPHY.TRP` and forwards `--vita-trophy SGNL00001_00=<path>` on `vpk` builds (including `--release`, which also verifies `sce_sys/trophy/SGNL00001_00/TROPHY.TRP` inside the VPK). Pass `--no-trophies` to opt out on local dev builds, `--vita-trophy SGNL00001_00=<path>` to supply a custom pack, or `--export-trophies [DIR]` to generate the pack standalone.

## Runtime Wiring & Verification

- **`recovered/compat/VitaTrophies.cs` (strict C# 5, compiled into `FmodCompat`):**
  - Declares `Radical.Trophy.Available()` and `Radical.Trophy.Unlock(int)` icalls wrapped in `try/catch` (catching `MissingMethodException` so older PC builds never crash).
  - Registers via `[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]` and `SceneManager.sceneLoaded` (dormant unless `Radical.Trophy.Available()` returns `true`).
  - Reflectively binds `GlobalStats.onAchievement` (delegate `GlobalStats.achievementWon`) to map all 13 internal IDs (`all`->`0`, `pen`..`hrd`->`1..12`) to `Radical.Trophy.Unlock(id)`.
  - Calls `GlobalStats.LoadAchs()` and backfills already-earned `FileBasedPrefs.GetBool("ach_" + id, false)` keys on startup and scene load (also unlocking `0` when all 12 `pen..hrd` are earned), deduplicated per session via `bool[13]`.
- **Local PC verification:** run `python -I -m unittest tests/test_trophies.py -v`, `python -I tools/signalis_trophies.py`, and a headless PC run with `RADICAL_TROPHIES_TEST=1` (logs `trophy: unlock id=<N> (pc stub)` in `work/run/radical.log`).
