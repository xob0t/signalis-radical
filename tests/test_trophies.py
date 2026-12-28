"""Unit tests for SIGNALIS's PS Vita native trophy support (`SGNL00001_00`).

Zero-network, zero-game-install tests covering:
  - `trophies.lock` <-> `recovered/compat/VitaTrophies.cs` exact 13-trophy parity
    (0=all/ACH_13 Platinum, 1..12=pen..hrd/ACH_1..ACH_12; 1P/10G/2S/0B = 960 pts).
  - Strict C# 5 compile (`-langversion:5 -warnaserror+`) and runtime smoke test of
    `recovered/compat/VitaTrophies.cs` (reflection subscription to `GlobalStats.onAchievement`,
    `GlobalStats.LoadAchs()` + `FileBasedPrefs.GetBool("ach_*", false)` backfill, session
    dedup `bool[13]`, Platinum auto-unlock when all 12 regular trophies earned, and
    safe `MissingMethodException` handling).
  - `load_lock` / `load_lock_specs` validation (gaps, duplicates, ID 0, invalid grade/hidden).
  - `fit_grades` budget invariants, rarity monotonicity, determinism, `small` policy, and errors.
  - `parse_steam_ssr_html` + mocked HTTP fetch + offline fallback.
  - Online-mocked (with UTF-8 German umlauts & `ACH_13` Platinum) vs `--offline` byte-identical
    `TROPCONF.SFM`, non-blank `<detail>`, `verify_trp_file` strict checks, `dump_trp_file`,
    `export_meta` / `build_trp_from_web_base`, and `trp.pack_vpk_trophy` round-trip.
  - `scripts/vita/build.py` `--vita-trophy`, `--no-trophies`, `--export-trophies`, and
    `verify_release_vpk` checks.
"""

import hashlib
import importlib.util
import io
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path
from unittest import mock

from PIL import Image, ImageDraw

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO))
sys.path.insert(0, str(REPO / "tools"))

import signalis_trophies as ST  # noqa: E402

TRP = ST._load_radical_trp()

EXPECTED_INTERNAL_TO_ID = {
    "all": 0,
    "pen": 1,
    "det": 2,
    "med": 3,
    "res": 4,
    "lab": 5,
    "mem": 6,
    "end": 7,
    "die": 8,
    "gun": 9,
    "rfl": 10,
    "bad": 11,
    "hrd": 12,
}


def _load_vita_build():
    spec = importlib.util.spec_from_file_location("signalis_vita_build", REPO / "scripts" / "vita" / "build.py")
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def _find_csc():
    env = os.environ.get("RADICAL_CSC")
    if env and Path(env).is_file():
        return Path(env)
    win_csc = Path(r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe")
    if win_csc.is_file():
        return win_csc
    for name in ("csc", "mcs"):
        found = shutil.which(name)
        if found:
            return Path(found)
    return None


def _make_jpg(size, color):
    im = Image.new("RGB", size, color)
    ImageDraw.Draw(im).ellipse([8, 8, size[0] - 9, size[1] - 9], fill=(196, 28, 34))
    buf = io.BytesIO()
    im.save(buf, format="JPEG", quality=90)
    return buf.getvalue()


class _FakeResp:
    def __init__(self, data):
        self._data = data

    def read(self):
        return self._data

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        return False


CSHARP_STUBS_AND_DRIVER = r"""
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityEngine
{
    public enum RuntimeInitializeLoadType { AfterSceneLoad, BeforeSceneLoad }

    [AttributeUsage(AttributeTargets.Method)]
    public class RuntimeInitializeOnLoadMethodAttribute : Attribute
    {
        public RuntimeInitializeOnLoadMethodAttribute() { }
        public RuntimeInitializeOnLoadMethodAttribute(RuntimeInitializeLoadType loadType) { }
    }
}

namespace UnityEngine.SceneManagement
{
    public struct Scene
    {
        public int handle;
        public string name;
    }

    public enum LoadSceneMode { Single, Additive }

    public static class SceneManager
    {
        public static event Action<Scene, LoadSceneMode> sceneLoaded;

        public static void RaiseLoaded(string name)
        {
            if (sceneLoaded != null)
            {
                Scene s = new Scene();
                s.handle = 1;
                s.name = name;
                sceneLoaded(s, LoadSceneMode.Single);
            }
        }
    }
}

public static class FileBasedPrefs
{
    public static readonly Dictionary<string, bool> Bools = new Dictionary<string, bool>();

    public static bool GetBool(string key, bool defaultValue)
    {
        bool val;
        return Bools.TryGetValue(key, out val) ? val : defaultValue;
    }
}

public class GlobalStats
{
    public delegate void achievementWon(string id);
    public static event achievementWon onAchievement;
    public static int LoadAchsCalls;

    public static void LoadAchs()
    {
        LoadAchsCalls++;
    }

    public static void Fire(string id)
    {
        achievementWon ev = onAchievement;
        if (ev != null) ev(id);
    }
}

static class VitaTrophiesSmokeDriver
{
    static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception("ASSERT FAILED: " + msg);
    }

    static int Main()
    {
        // 1. Default native icall path must never throw on .NET Framework without Radical runtime.
        Assert(!Signalis.VitaTrophies.Available(), "Available() returns false without native icall");
        Assert(!Signalis.VitaTrophies.Unlock(1), "Unlock() returns false without native icall");

        // 2. Verify all 13 internal IDs map 1:1 with shipped PS4 IDs 0..12.
        string[] expected = { "all", "pen", "det", "med", "res", "lab", "mem", "end", "die", "gun", "rfl", "bad", "hrd" };
        for (int i = 0; i < expected.Length; i++)
        {
            Assert(Signalis.VitaTrophies.MapAchievementId(expected[i]) == i, "map " + expected[i]);
            Assert(Signalis.VitaTrophies.MapAchievementId(" " + expected[i].ToUpperInvariant() + " ") == i, "map upper " + expected[i]);
        }
        Assert(Signalis.VitaTrophies.MapAchievementId(null) == -1, "map null");
        Assert(Signalis.VitaTrophies.MapAchievementId("") == -1, "map empty");
        Assert(Signalis.VitaTrophies.MapAchievementId("unknown") == -1, "map unknown");

        // 3. Test startup backfill + reflection subscription + deduplication + Platinum auto-unlock.
        Signalis.VitaTrophies.ResetForTests();
        var unlockedCalls = new List<int>();
        Signalis.VitaTrophies.TestAvailableOverride = delegate { return true; };
        Signalis.VitaTrophies.TestUnlockOverride = delegate(int id)
        {
            unlockedCalls.Add(id);
            return true;
        };

        FileBasedPrefs.Bools["ach_pen"] = true;
        FileBasedPrefs.Bools["ach_die"] = true;

        Signalis.VitaTrophies.EnsureInitialized();
        Assert(GlobalStats.LoadAchsCalls >= 1, "LoadAchs called on init backfill");
        Assert(unlockedCalls.Count == 2 && unlockedCalls[0] == 1 && unlockedCalls[1] == 8, "backfilled pen(1) and die(8)");

        // Firing already-unlocked achievement must be deduplicated by bool[13].
        GlobalStats.Fire("pen");
        Assert(unlockedCalls.Count == 2, "duplicate pen suppressed");

        // Firing live achievements through GlobalStats.onAchievement reflection delegate.
        GlobalStats.Fire("det");
        GlobalStats.Fire("gun");
        Assert(unlockedCalls.Count == 4 && unlockedCalls[2] == 2 && unlockedCalls[3] == 9, "live det(2) and gun(9)");

        // Unlock remaining regular achievements via scene load backfill -> should also unlock Platinum (0).
        string[] rest = { "med", "res", "lab", "mem", "end", "rfl", "bad", "hrd" };
        for (int i = 0; i < rest.Length; i++)
            FileBasedPrefs.Bools["ach_" + rest[i]] = true;

        SceneManager.RaiseLoaded("EndCredits");
        Assert(unlockedCalls.Contains(0), "platinum 0 unlocked when all 12 regular earned");
        Assert(unlockedCalls.Count == 13, "all 13 unique trophies unlocked exactly once");

        // Second scene load must not re-fire any unlocks.
        SceneManager.RaiseLoaded("TitleScreen");
        Assert(unlockedCalls.Count == 13, "no duplicate unlocks on subsequent scene loads");

        Console.WriteLine("SIGNALIS_VITA_TROPHIES_OK");
        return 0;
    }
}
"""


class LockAndCSharpParityTests(unittest.TestCase):
    def test_trophies_lock_and_vita_trophies_cs_exact_parity(self):
        lock_specs = ST.load_lock_specs()
        self.assertEqual(len(lock_specs), 12)
        self.assertEqual([r["id"] for r in lock_specs], list(range(1, 13)))
        self.assertEqual([r["api_name"] for r in lock_specs], [f"ACH_{i}" for i in range(1, 13)])

        # Verify pinned grade budget (10G + 2S + 0B = 960 pts within Sony large 950..1050).
        counts = {"G": 0, "S": 0, "B": 0}
        pts = 0
        for row in lock_specs:
            self.assertIn(row["ttype"], ("G", "S", "B"))
            self.assertTrue(row["hidden"])
            counts[row["ttype"]] += 1
            pts += ST.TROPHY_POINTS[row["ttype"]]
        self.assertEqual(counts, {"G": 10, "S": 2, "B": 0})
        self.assertEqual(pts, 960)
        # Silver trophies are ID 1 (pen) and ID 8 (die); all other regular trophies are Gold.
        silver_ids = {r["id"] for r in lock_specs if r["ttype"] == "S"}
        self.assertEqual(silver_ids, {1, 8})

        cs_text = (REPO / "recovered" / "compat" / "VitaTrophies.cs").read_text(encoding="utf-8")
        cases = re.findall(r'case\s+"([a-z0-9_]+)"\s*:\s*return\s+(\d+)\s*;', cs_text)
        self.assertEqual(len(cases), 13, "VitaTrophies.cs must map all 13 internal IDs")
        cs_map = {key: int(tid) for key, tid in cases}
        self.assertEqual(cs_map, EXPECTED_INTERNAL_TO_ID)

    def test_vita_trophies_cs_strict_csharp5_compile_and_smoke(self):
        csc = _find_csc()
        if csc is None:
            self.skipTest("csc/mcs not available")
        cs_src = REPO / "recovered" / "compat" / "VitaTrophies.cs"
        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            driver = t / "Driver.cs"
            exe = t / "VitaTrophiesSmoke.exe"
            driver.write_text(CSHARP_STUBS_AND_DRIVER, encoding="utf-8")
            cmd = [
                str(csc), "-nologo", "-langversion:5", "-warnaserror+",
                f"-out:{exe}", str(cs_src), str(driver),
            ]
            build = subprocess.run(cmd, capture_output=True, text=True)
            self.assertEqual(build.returncode, 0, f"csc failed:\n{build.stdout}\n{build.stderr}")

            run_cmd = [str(exe)] if os.name == "nt" else ["mono", str(exe)]
            res = subprocess.run(run_cmd, capture_output=True, text=True)
            self.assertEqual(res.returncode, 0, f"smoke failed:\n{res.stdout}\n{res.stderr}")
            self.assertIn("SIGNALIS_VITA_TROPHIES_OK", res.stdout)

    def test_load_lock_rejects_gaps_duplicates_zero_and_bad_columns(self):
        with tempfile.TemporaryDirectory() as tmp:
            p = Path(tmp) / "bad.lock"
            bad_inputs = [
                "1\tACH_1\tS\tyes\n3\tACH_3\tG\tyes\n",
                "1\tACH_1\tS\tyes\n2\tACH_1\tG\tyes\n",
                "0\tACH_13\tG\tno\n1\tACH_1\tS\tyes\n",
                "1\tACH_1\tP\tyes\n",
                "1\tACH_1\tS\tmaybe\n",
                "1\tACH_1\tS\n",
            ]
            for text in bad_inputs:
                p.write_text(text, encoding="utf-8")
                with self.subTest(text=text), self.assertRaises(ValueError):
                    ST.load_lock_specs(p)


class FitGradesTests(unittest.TestCase):
    def test_large_policy_budget_monotonicity_and_determinism(self):
        items = [{"id": i, "percent": 4.0 + i * 7.0} for i in range(1, 13)]
        g1 = ST.fit_grades(items, policy="large")
        g2 = ST.fit_grades(list(reversed(items)), policy="large")
        self.assertEqual(g1, g2)

        pts = sum(ST.TROPHY_POINTS[g] for g in g1.values())
        self.assertTrue(950 <= pts <= 1050, pts)

        rank = {"G": 3, "S": 2, "B": 1}
        for i in range(1, 12):
            self.assertGreaterEqual(rank[g1[i]], rank[g1[i + 1]])

    def test_offline_none_percentages_fit_budget_deterministically(self):
        items = [{"id": i, "percent": None} for i in range(1, 13)]
        g1 = ST.fit_grades(items, policy="large")
        g2 = ST.fit_grades(items, policy="large")
        self.assertEqual(g1, g2)
        pts = sum(ST.TROPHY_POINTS[g] for g in g1.values())
        self.assertTrue(950 <= pts <= 1050, pts)

    def test_small_policy_and_impossible_counts(self):
        items = [{"id": i, "percent": float(i * 6)} for i in range(1, 13)]
        grades = ST.fit_grades(items, policy="small")
        pts = sum(ST.TROPHY_POINTS[g] for g in grades.values())
        self.assertTrue(285 <= pts <= 315, pts)

        with self.assertRaises(ValueError):
            ST.fit_grades([{"id": i, "percent": 50.0} for i in range(1, 5)], policy="large")


class PackVerifyFetchAndVpkTests(unittest.TestCase):
    def _mock_steam_cache(self, cache_dir: Path, lock_rows):
        icons_dir = cache_dir / "icons"
        icons_dir.mkdir(parents=True, exist_ok=True)
        achs = {}
        for tid, api_name in lock_rows:
            icon_file = f"{api_name}.jpg"
            (icons_dir / icon_file).write_bytes(_make_jpg((256, 256), (40 + tid * 10, 24, 34)))
            achs[api_name] = {
                "api_name": api_name,
                "name": f"Übung {tid}",
                "detail": " " if tid % 4 == 0 else f"Description for trophy {tid}.",
                "hidden": True,
                "percent": round(4.5 + tid * 6.5, 2),
                "icon_achieved": f"hash{tid:02d}.jpg",
                "icon_file": icon_file,
            }
        # Include ACH_13 Platinum entry in mocked Steam cache.
        plat_file = "ACH_13.jpg"
        (icons_dir / plat_file).write_bytes(_make_jpg((256, 256), (196, 28, 34)))
        achs["ACH_13"] = {
            "api_name": "ACH_13",
            "name": "Sample Platinum",
            "detail": "Complete all trophies.",
            "hidden": True,
            "percent": 4.5,
            "icon_achieved": "hash13.jpg",
            "icon_file": plat_file,
        }
        doc = {"format": 1, "steam_app_id": ST.STEAM_APP_ID, "achievements": achs}
        (cache_dir / "steam_achievements.json").write_text(json.dumps(doc), encoding="utf-8")
        return doc

    def test_offline_build_verify_dump_and_pack_vpk_trophy(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            out_dir = root / "out"
            trp_path = ST.build_trophies(
                out_dir=out_dir,
                store_dir=root / "missing-store",
                offline=True,
                log=None,
            )
            self.assertTrue(trp_path.is_file())
            self.assertTrue((out_dir / "trophies.tsv").is_file())

            info = ST.verify_trp_file(trp_path, use_pubcmd=False, log=None)
            self.assertEqual(info["comm_id"], "SGNL00001_00")
            self.assertEqual(info["trophies"], 13)
            self.assertEqual(info["points"], 960)
            self.assertEqual(info["policy"], "large")
            self.assertEqual(info["entries"], 16)  # TROPCONF, TROP, ICON0, TROP000..012

            dump_dir = root / "dump"
            entries = ST.dump_trp_file(trp_path, extract_dir=dump_dir, log=None)
            self.assertIn("TROPCONF.SFM", entries)
            self.assertIn("TROP.SFM", entries)
            self.assertIn("ICON0.PNG", entries)
            self.assertIn("TROP000.PNG", entries)
            self.assertIn("TROP012.PNG", entries)
            self.assertTrue((dump_dir / "TROP000.PNG").is_file())
            self.assertTrue((dump_dir / "TROP012.PNG").is_file())

            # Pack into a synthetic VPK and verify injection.
            vpk_in = root / "in.vpk"
            vpk_out = root / "out.vpk"
            with zipfile.ZipFile(vpk_in, "w") as zf:
                zf.writestr("eboot.bin", b"FAKE-EBOOT")
                zf.writestr("radical-game.txt", b"title_id SGNL00001\n")
            digest = TRP.pack_vpk_trophy(vpk_in, "SGNL00001_00", trp_path, out_vpk=vpk_out)
            self.assertEqual(len(digest), 64)
            with zipfile.ZipFile(vpk_out, "r") as zf:
                member = "sce_sys/trophy/SGNL00001_00/TROPHY.TRP"
                self.assertIn(member, zf.namelist())
                self.assertEqual(zf.getinfo(member).compress_type, zipfile.ZIP_STORED)
                self.assertEqual(zf.read(member), trp_path.read_bytes())

    def test_online_mocked_and_offline_produce_byte_identical_tropconf_sfm(self):
        lock_specs = ST.load_lock_specs()
        lock_rows = [(r["id"], r["api_name"]) for r in lock_specs]
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            cache = root / "cache"
            self._mock_steam_cache(cache, lock_rows)
            store = root / "store"
            store.mkdir()
            cap_bytes = _make_jpg((616, 353), (24, 24, 28))
            (store / "capsule.jpg").write_bytes(cap_bytes)
            syn_la = root / "livearea.json"
            syn_la.write_text(
                json.dumps({"sources": {"capsule.jpg": ["capsule_616x353.jpg", hashlib.sha256(cap_bytes).hexdigest()]}}),
                encoding="utf-8",
            )

            with mock.patch.object(ST, "DEFAULT_LIVEAREA_CFG", syn_la):
                p_cached_1 = ST.build_trophies(
                    out_dir=root / "c1", cache_dir=cache, store_dir=store, offline=True, log=None
                )
                p_cached_2 = ST.build_trophies(
                    out_dir=root / "c2", cache_dir=cache, store_dir=store, offline=True, log=None
                )
            self.assertEqual(p_cached_1.read_bytes(), p_cached_2.read_bytes())

            p_offline = ST.build_trophies(
                out_dir=root / "off",
                cache_dir=root / "empty-cache",
                store_dir=root / "missing-store",
                offline=True,
                log=None,
            )

            cached_entries = TRP.verify_trp_comm_id(p_cached_1.read_bytes(), "SGNL00001_00")
            offline_entries = TRP.verify_trp_comm_id(p_offline.read_bytes(), "SGNL00001_00")
            self.assertEqual(cached_entries["TROPCONF.SFM"], offline_entries["TROPCONF.SFM"])

            trop_root = ET.fromstring(cached_entries["TROP.SFM"])
            trophies_xml = trop_root.findall("trophy")
            self.assertEqual(len(trophies_xml), 13)
            self.assertEqual(trophies_xml[0].attrib["hidden"], "no")
            self.assertEqual(trophies_xml[0].findtext("name"), "Sample Platinum")
            for node in trophies_xml:
                detail = (node.findtext("detail") or "").strip()
                self.assertTrue(detail, f"trophy {node.attrib['id']} has blank <detail>")

            # Also verify export_meta + build_trp_from_web_base round-trip.
            web_dir = root / "web"
            with mock.patch.object(ST, "DEFAULT_LIVEAREA_CFG", syn_la):
                ST.export_meta(
                    web_dir / "trophies.json",
                    icons_zip=web_dir / "trophy_icons.zip",
                    cache_dir=cache,
                    store_dir=store,
                    offline=True,
                    log=None,
                )
            web_trp = ST.build_trp_from_web_base(web_dir, log=None)
            self.assertEqual(web_trp, p_cached_1.read_bytes())

    def test_parse_steam_ssr_and_fetch_steam_cache(self):
        ssr_query = {
            "queries": [
                {
                    "queryKey": ["achievements", 1262350, "schema_v2"],
                    "state": {
                        "data": {
                            "groups": [
                                {
                                    "achievements": [
                                        {
                                            "internal_key": 1,
                                            "api_name": "ACH_1",
                                            "name": "Sample Chapter 1",
                                            "description": " ",
                                            "hidden": True,
                                            "icon_achieved": "aaa.jpg",
                                        },
                                        {
                                            "internal_key": 13,
                                            "api_name": "ACH_13",
                                            "name": "Sample Platinum",
                                            "description": "Complete everything.",
                                            "hidden": True,
                                            "icon_achieved": "bbb.jpg",
                                        },
                                    ]
                                }
                            ]
                        }
                    },
                },
                {
                    "queryKey": ["achievements", 1262350, "globalpercentages"],
                    "state": {"data": {"percentages": {"1": 89.0, "13": 4.4}}},
                },
            ]
        }
        ssr_doc = {"renderContext": {"queryData": json.dumps(ssr_query)}}
        html = f'<html><script id="valve-ssr-data">{json.dumps(ssr_doc)}</script></html>'.encode("utf-8")
        pct_api = json.dumps({
            "achievementpercentages": {
                "achievements": [
                    {"name": "ACH_1", "percent": 89.5},
                    {"name": "ACH_13", "percent": 4.5},
                ]
            }
        }).encode("utf-8")
        icon_bytes = _make_jpg((256, 256), (196, 28, 34))

        def opener(req, timeout=20):
            url = req.full_url
            if "steamcommunity.com/stats/" in url:
                return _FakeResp(html)
            if "GetGlobalAchievementPercentagesForApp" in url:
                return _FakeResp(pct_api)
            if url.endswith(("/aaa.jpg", "/bbb.jpg")):
                return _FakeResp(icon_bytes)
            raise AssertionError(f"unexpected URL {url}")

        with tempfile.TemporaryDirectory() as tmp:
            cache = Path(tmp) / "cache"
            res = ST.fetch_steam_cache(cache, log=None, opener=opener)
            self.assertEqual(set(res["achievements"]), {"ACH_1", "ACH_13"})
            self.assertEqual(res["achievements"]["ACH_1"]["percent"], 89.5)
            self.assertTrue(res["achievements"]["ACH_1"]["hidden"])
            self.assertEqual(res["achievements"]["ACH_13"]["percent"], 4.5)
            self.assertTrue((cache / "icons" / "ACH_1.jpg").is_file())
            self.assertTrue((cache / "icons" / "ACH_13.jpg").is_file())

    def test_strict_verify_and_store_pin_validation(self):
        lock_specs = ST.load_lock_specs()
        meta_offline = ST.build_meta_dict(lock_specs, None)
        trp_offline, _ = ST.build_trp_from_meta(meta_offline, {}, log=None)

        with tempfile.TemporaryDirectory() as td:
            tdp = Path(td)
            # Tampered cached store image must be ignored against livearea.json SHA-256 pin.
            bad_store = tdp / "store"
            bad_store.mkdir()
            (bad_store / "capsule.jpg").write_bytes(
                ST._encode_rgba_png(Image.new("RGBA", (64, 64), (1, 2, 3, 255)))
            )
            loaded = ST._load_store_sources_local(bad_store, offline=True, log=None)
            self.assertNotIn("capsule.jpg", loaded)

            # Duplicate ID in TROP.SFM must fail verify_trp_file.
            entries = TRP.unpack_trp(trp_offline)
            bad_trop = dict(entries)
            bad_trop["TROP.SFM"] = bad_trop["TROP.SFM"].replace(b'id="002"', b'id="001"', 1)
            p_bad = tdp / "dup_id.trp"
            p_bad.write_bytes(TRP.pack_trp(list(bad_trop.items())))
            with self.assertRaises(TRP.TrpError):
                ST.verify_trp_file(p_bad, use_pubcmd=False, log=None)

            # psp2pubcmd unexpected diagnostics or abnormal exit must fail; expected unsigned passes.
            p_ok = tdp / "ok.trp"
            p_ok.write_bytes(trp_offline)
            fake_pub = tdp / "psp2pubcmd.exe"
            fake_pub.write_bytes(b"")

            with mock.patch.object(ST, "find_psp2pubcmd", return_value=fake_pub), \
                    mock.patch.object(
                        ST.subprocess,
                        "run",
                        return_value=mock.Mock(
                            returncode=1,
                            stdout="[Error]\tTROPHY.TRP:TROPCONF.SFM: Not signed.\n",
                            stderr="",
                        ),
                    ):
                info = ST.verify_trp_file(p_ok, use_pubcmd=True, log=None)
                self.assertEqual(info["pubcmd"], "ok")

            for rc, out in (
                (1, "[Error]\tTROPHY.TRP:TROPCONF.SFM: Not signed.\n[Fatal]\tCannot parse trophy definitions\n"),
                (-1, "[Error]\tTROPHY.TRP:TROPCONF.SFM: Not signed.\n"),
                (1, "[Info]\tOnly info line\n"),
            ):
                with mock.patch.object(ST, "find_psp2pubcmd", return_value=fake_pub), \
                        mock.patch.object(
                            ST.subprocess,
                            "run",
                            return_value=mock.Mock(returncode=rc, stdout=out, stderr=""),
                        ):
                    with self.assertRaises(RuntimeError):
                        ST.verify_trp_file(p_ok, use_pubcmd=True, log=None)


class VitaBuildWrapperTrophyTests(unittest.TestCase):
    def test_build_py_trophy_flags_and_release_vpk_verification(self):
        vb = _load_vita_build()
        self.assertEqual(vb.TROPHIES_COMM_ID, "SGNL00001_00")

        forwarded, no_trp, export_dir = vb.parse_trophy_args(["--export-trophies", "out_dir", "vpk"])
        self.assertEqual(forwarded, ["vpk"])
        self.assertFalse(no_trp)
        self.assertEqual(export_dir, "out_dir")

        forwarded, no_trp, export_dir = vb.parse_trophy_args(["--no-trophies", "vpk"])
        self.assertEqual(forwarded, ["vpk"])
        self.assertTrue(no_trp)
        self.assertIsNone(export_dir)
        self.assertFalse(vb.want_trophies(["vpk"], no_trophies=True))
        self.assertTrue(vb.want_trophies(["vpk"], no_trophies=False))
        self.assertFalse(vb.want_trophies(["repair"], no_trophies=False))

        cmd = vb.build_command(
            Path("/fake/radical"),
            Path("/fake/game"),
            ["vpk"],
            schemas=Path("/fake/schemas"),
            trophy=Path("/fake/TROPHY.TRP"),
        )
        idx = cmd.index("--vita-trophy")
        self.assertEqual(cmd[idx + 1], f"SGNL00001_00={Path('/fake/TROPHY.TRP')}")

        with self.assertRaises(ValueError):
            vb.build_command(Path("/fake/radical"), Path("/fake/game"), ["--release", "--no-trophies"], release=True)
        with self.assertRaises(ValueError):
            vb.build_command(
                Path("/fake/radical"),
                Path("/fake/game"),
                ["--no-trophies", "--vita-trophy", "SGNL00001_00=/x.trp"],
            )

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            vpk_missing = root / "missing_trp.vpk"
            with zipfile.ZipFile(vpk_missing, "w") as zf:
                zf.writestr("cg-jobs.bin", b"RCGJ1234")
                zf.writestr("radical-game.txt", b"title_id SGNL00001\n")
            with self.assertRaises(ValueError):
                vb.verify_release_vpk(vpk_missing)

            vpk_ok = root / "ok.vpk"
            with zipfile.ZipFile(vpk_ok, "w") as zf:
                zf.writestr("cg-jobs.bin", b"RCGJ1234")
                zf.writestr("radical-game.txt", b"title_id SGNL00001\n")
                zf.writestr("sce_sys/trophy/SGNL00001_00/TROPHY.TRP", b"\xdc\xa2\x4d\x00" + b"\x00" * 64)
            self.assertEqual(vb.verify_release_vpk(vpk_ok), 8)


if __name__ == "__main__":
    unittest.main()
