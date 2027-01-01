"""Run the port's asset converters against browser-local, read-only files."""
import gc
import json
from pathlib import Path

DATA = Path("/data")
OUT = Path("/out")


def setup():
    import sys
    import types
    from functools import partial
    import radical_dxt
    import texture_fallback as codecs

    # Pyodide has no native extensions for these UnityPy imports.
    for name, attrs in (
        ("etcpak", {"compress_bc1": partial(codecs.compress_bc1, dxt=radical_dxt),
                    "compress_bc3": partial(codecs.compress_bc3, dxt=radical_dxt)}),
        ("texture2ddecoder", {"unpack_unity_crunch": codecs.unpack_unity_crunch}),
        ("astc_encoder", {}),
        ("fmod_toolkit", {}),
    ):
        module = types.ModuleType(name)
        vars(module).update(attrs)
        sys.modules.setdefault(name, module)


def unpack(emit):
    # Store unpacked members as browser-managed chunks outside the WASM heap.
    import unityfs
    with unityfs.UnityFS("/game/SIGNALIS_Data/data.unity3d") as bundle:
        for entry in bundle.entries:
            name = entry.path
            if "\\" in name or ":" in name or any(p in ("", ".", "..") for p in name.split("/")):
                raise ValueError(f"Unexpected bundle entry {name!r}")
            for start in range(0, entry.size, 4 << 20):
                emit(name, bundle.read_slice(entry, start, 4 << 20))
            emit(name, None)


def hints():
    import engine_classes
    import persistent_calls
    names, errors = engine_classes.scan(DATA)
    if errors:
        raise ValueError(f"Failed to read engine classes: {errors[0]}")
    targets, _ = persistent_calls.scan(DATA)
    engine_classes.write_list(names, OUT / "engine-classes.txt")
    persistent_calls.write_tsv(targets, OUT / "persistent-calls.tsv")
    print(f"Found {len(names)} engine classes and {len(targets)} persistent call targets")


def audio():
    import export_fmod
    dest = OUT / "data/StreamingAssets/events.json"
    dest.parent.mkdir(parents=True, exist_ok=True)
    export_fmod.export_signalis_fmod(Path("/game"), dest, radical_root=Path("/py"))


def shaders():
    import cg_jobs as cg
    import shader_catalog
    import vita_first_use
    import UnityPy
    catalog = cg.load_builtin_cg(json.loads(Path("/base/builtin-cg.json").read_bytes()))
    programs = cg.load_cg_programs(Path("/base/cg/cg-programs.txt"))
    wanted = {p.shader for p in programs + catalog.programs}
    specs = []
    shader_ids = []
    gate_assets = []

    def scan(_dump, directory, _schemas, name):
        env = UnityPy.load(str(directory / name))
        try:
            sf = next(iter(env.files.values()))
            gate_assets.extend(vita_first_use.gate_assets(name, sf.objects.values()))
            names = []
            for obj in sf.objects.values():
                if obj.type.value != 48:
                    continue
                tree = obj.read_typetree()
                shader = tree["m_ParsedForm"]["m_Name"]
                if shader:
                    names.append(shader)
                    shader_ids.append((name, shader, obj.path_id))
                spec = cg.parse_shader_object(tree, cg_shader_names=wanted)
                if spec is not None:
                    specs.append(spec)
            return names, [cg._external_name(ext.path) for ext in sf.externals if ext.path]
        finally:
            cg._close_unitypy_env(env)

    blob = shader_catalog.generate(DATA, None, None, scanner=scan)
    (OUT / "data").mkdir(exist_ok=True)
    (OUT / "data/radical-shaders.bin").write_bytes(blob)
    (OUT / "data/radical-first-use.txt").write_bytes(vita_first_use.manifest(shader_ids, gate_assets))
    jobs = cg.generate_cg_jobs(specs, game_programs=programs, builtin_cg=catalog)
    (OUT / "cg-jobs.bin").write_bytes(cg.encode_launch_jobs(jobs))
    print(f"Prepared {len(jobs)} shader keys")


def textures(build, report):
    import build_vita_textures as tex
    import subst
    writer = subst.Writer(build, lz4=True, preswizzle_dxt=True)
    files = sorted(f.name for f in DATA.iterdir() if f.name.endswith(".assets") or
                   (f.name.startswith("level") and f.name[5:].isdigit()))
    for i, name in enumerate(files):
        job = (str(DATA), name, None, None, "/py", tex.VITA_MAX_WORLD, tex.VITA_MAX_UI,
               tex.VITA_MAX_LIGHTMAP, tex.VITA_MAX_ALPHA8)
        for key, info, fmt, w, h, mips, pixels, decision in tex.build_file(job):
            if info is None:
                raise ValueError(f"{key}: {decision['error']}")
            writer.add(*key, subst.AssetInfo(**info), getattr(subst, fmt), w, h, mips, pixels,
                       approved_readable=False)
        report((i + 1) / len(files), f"Converted {len(writer.items)} textures")
        gc.collect()
    writer.items.sort(key=lambda row: (row[0], row[1]))
    manifest = writer.write(OUT / "data" / subst.DEFAULT_FOLDER)
    _, digests = subst.verify_pack(manifest)
    (OUT / "data" / subst.REQUIRED_NAME).write_text(digests[manifest.name] + "\n", encoding="ascii")
