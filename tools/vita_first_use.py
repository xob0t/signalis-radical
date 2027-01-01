"""Generate Radical's scene preload list from the player's own Unity objects."""

STANDARD = ("resources.assets", "Standard")
TOON = ("resources.assets", "Toon/Cutoff with Emission")
MIRROR = ("sharedassets8.assets", "Custom/Mirror Transparent Test")
DEPTH_MASK = ("sharedassets5.assets", "DepthMask")
CUTOUT = ("sharedassets0.assets", "Unlit/Transparent Cutout")
TARGETS = (STANDARD, TOON, MIRROR, DEPTH_MASK, CUTOUT)

# Serialized sizes in the pinned build. Resolve path IDs locally and reject drift.
GATE_ASSETS = {
    ("sharedassets9.assets", 28, "snowblind"): 148,
    ("sharedassets8.assets", 28, "ultrawide_bars"): 152,
    ("sharedassets9.assets", 28, "snowblind_eyes_endpos"): 160,
    ("resources.assets", 28, "Stele_1"): 140,
    ("sharedassets9.assets", 28, "TheHole_terrain"): 152,
    ("resources.assets", 28, "Noise1"): 140,
    ("sharedassets9.assets", 43, "SnowGround"): 1520680,
    ("sharedassets9.assets", 43, "SnowGroundSimple"): 671036,
    ("sharedassets9.assets", 43, "Terrain_for_hole"): 55372,
}
GATE_FILES = {file for file, _, _ in GATE_ASSETS}


def gate_assets(file, objects):
    """Read names only. Mesh geometry and texture pixels stay in the player's files."""
    if file not in GATE_FILES:
        return
    for obj in objects:
        if obj.type.value in (28, 43):
            key = (file, obj.type.value, obj.peek_name())
            if key in GATE_ASSETS:
                yield key, obj.path_id, obj.byte_size


def scan(data):
    """The browser supplies these same records from its existing shader catalog scan."""
    import UnityPy

    shaders, assets = [], []
    for name in sorted({file for file, _ in TARGETS} | GATE_FILES):
        with (data / name).open("rb") as stream:
            file = next(iter(UnityPy.load(stream).files.values()))
            assets.extend(gate_assets(name, file.objects.values()))
            for obj in file.objects.values():
                if obj.type.value == 48:
                    shaders.append((name, obj.read_typetree()["m_ParsedForm"]["m_Name"], obj.path_id))
    return shaders, assets


def _forward(surface=(), fragment=(), lights=("SPOT",), *, glossy_off=False):
    # ForwardBase has two vertex lighting modes and one shared fragment program.
    base = ("DIRECTIONAL", "LIGHTPROBE_SH", *surface)
    yield 0, "vs", base
    yield 0, "vs", (*base, "VERTEXLIGHT_ON")
    gloss = ("_GLOSSYREFLECTIONS_OFF",) if glossy_off else ()
    yield 0, "ps", (*base, *fragment, *gloss)
    for light in lights:
        # Startup already draws the opaque directional add vertex program.
        if light == "DIRECTIONAL":
            if surface:
                yield 1, "vs", (light, *surface)
            yield 1, "ps", (light, *surface, *fragment)
        else:
            yield 1, "vs", (*surface, light)
            yield 1, "ps", (*surface, *fragment, light)


def _standard():
    # Only the surface and light combinations first drawn when the pod opens.
    spec = ("_SPECULARHIGHLIGHTS_OFF",)
    cutout = ("_ALPHATEST_ON",)
    premul = ("_ALPHAPREMULTIPLY_ON",)
    metal = "_METALLICGLOSSMAP"
    lights = ("SPOT", "POINT", "DIRECTIONAL", "DIRECTIONAL_COOKIE")
    for surface in ((), cutout):
        yield from _forward(surface, spec, lights, glossy_off=True)
    yield 0, "ps", ("DIRECTIONAL", "LIGHTPROBE_SH", *cutout, "_EMISSION", *spec, "_GLOSSYREFLECTIONS_OFF")
    for surface in (cutout, premul):
        yield from _forward((*surface, metal), spec, glossy_off=True)
    yield from _forward(premul, glossy_off=True)
    yield from _forward(("_ALPHABLEND_ON",), ("_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A", *spec), glossy_off=True)


def _terrain(surface=(), *, smooth=False):
    # The Gate approach first draws fogged Standard with and without probes.
    # Albedo-alpha smoothness shares the plain material's vertex programs.
    fog = (*surface, "FOG_EXP2")
    alpha = ("_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A",) if smooth else ()
    fragment = (*fog, *alpha, "_SPECULARHIGHLIGHTS_OFF")
    for light in (("DIRECTIONAL",), ("DIRECTIONAL", "LIGHTPROBE_SH")):
        if not smooth:
            yield 0, "vs", (*light, *fog)
        yield 0, "ps", (*light, *fragment, "_GLOSSYREFLECTIONS_OFF")
    if not smooth:
        yield 0, "vs", ("DIRECTIONAL", "LIGHTPROBE_SH", *surface, "VERTEXLIGHT_ON", "FOG_EXP2")
        yield 1, "vs", (*fog, "SPOT")
    yield 1, "ps", (*fragment, "SPOT")


def _gate_exit():
    # The camera switch drops fog and uses a point light for the additive pass.
    yield from _forward(fragment=("_SPECULARHIGHLIGHTS_OFF",), lights=("POINT",), glossy_off=True)
    yield 0, "ps", ("DIRECTIONAL", "LIGHTPROBE_SH", "_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A",
                    "_SPECULARHIGHLIGHTS_OFF", "_GLOSSYREFLECTIONS_OFF")


def manifest(shaders, assets):
    ids = {}
    for file, name, path_id in shaders:
        key = (file, name)
        if key in TARGETS:
            if key in ids:
                raise ValueError(f"Ambiguous shader {name} in {file}")
            ids[key] = path_id

    lines = ["# radical first-use v1\n"]
    fog_only = ((0, "vs", ("FOG_EXP2",)), (0, "ps", ("FOG_EXP2",)))
    for scene, key, variants in (
        ("PEN_Wreck", STANDARD, _standard()),
        ("PEN_Wreck", TOON, _forward(lights=("POINT",))),
        ("PEN_Wreck", MIRROR, _forward()),
        ("PEN_Hole", STANDARD, _terrain()),
        ("PEN_Hole", DEPTH_MASK, fog_only),
        ("PEN_Hole", STANDARD, _terrain(("_PARALLAXMAP",))),
        ("PEN_Hole", STANDARD, _terrain(smooth=True)),
        ("PEN_Hole", CUTOUT, fog_only),
        ("PEN_Hole", STANDARD, _gate_exit()),
    ):
        file, name = key
        if key not in ids:
            raise ValueError(f"Missing shader {name} in {file}")
        for index, stage, keywords in variants:
            program = " ".join((stage, *keywords))
            lines.append(f"{scene}\tvar\t{file}\t{ids[key]}\tL\t48\t{index}\t{program}\n")

    asset_ids = {}
    for key, path_id, size in assets:
        if key in asset_ids:
            raise ValueError(f"Ambiguous Gate asset {key}")
        if size != GATE_ASSETS[key]:
            raise ValueError(f"Unexpected serialized size for {key}: {size}")
        asset_ids[key] = path_id
    for key, size in GATE_ASSETS.items():
        if key not in asset_ids:
            raise ValueError(f"Missing Gate asset {key}")
        file, cls, name = key
        # Upload textures during loading. Read mesh bytes ahead without instantiating them.
        kind, flag = ("tex", "L") if cls == 28 else ("obj", "S")
        lines.append(f"PEN_Hole\t{kind}\t{file}\t{asset_ids[key]}\t{flag}\t{cls}\t{size}\t{name}\n")
    return "".join(lines).encode("ascii")
