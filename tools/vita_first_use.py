"""Generate Radical's scene preload list from the player's own Unity shader objects."""

STANDARD = ("resources.assets", "Standard")
TOON = ("resources.assets", "Toon/Cutoff with Emission")
MIRROR = ("sharedassets8.assets", "Custom/Mirror Transparent Test")
TARGETS = (STANDARD, TOON, MIRROR)


def scan(data):
    """The browser supplies these same records from its existing shader catalog scan."""
    import UnityPy

    for name in sorted({file for file, _ in TARGETS}):
        with (data / name).open("rb") as stream:
            file = next(iter(UnityPy.load(stream).files.values()))
            for obj in file.objects.values():
                if obj.type.value == 48:
                    yield name, obj.read_typetree()["m_ParsedForm"]["m_Name"], obj.path_id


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


def manifest(shaders):
    ids = {}
    for file, name, path_id in shaders:
        key = (file, name)
        if key in TARGETS:
            if key in ids:
                raise ValueError(f"Ambiguous shader {name} in {file}")
            ids[key] = path_id

    lines = ["# radical first-use v1\n"]
    for key, variants in ((STANDARD, _standard()), (TOON, _forward(lights=("POINT",))), (MIRROR, _forward())):
        file, name = key
        if key not in ids:
            raise ValueError(f"Missing shader {name} in {file}")
        for index, stage, keywords in variants:
            program = " ".join((stage, *keywords))
            lines.append(f"PEN_Wreck\tvar\t{file}\t{ids[key]}\tL\t48\t{index}\t{program}\n")
    return "".join(lines).encode("ascii")
