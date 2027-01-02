"""Compare public event behavior with the installed 64-bit FMOD Studio 2.01.09."""
from contextlib import contextmanager
import ctypes as c
import hashlib
import struct
import uuid


# Approved metadata extent (including a final SND header) and total file size.
# Never use an untrusted chunk length as the amount to read from disk.
BANKS = {
    "Ambience": (22960, 10440224), "DET": (64238, 26635008), "Enemy": (243794, 3838048),
    "LAB": (85312, 27902624), "MED": (56426, 28783680), "Master": (214426, 2289952),
    "Master.strings": (28242, 28242), "Music": (5650, 4017984), "PEN": (135062, 41487264),
    "RES": (80456, 36089344), "ROT": (284140, 73688064), "Radio": (104998, 29281760),
    "UI": (87392, 10149248), "Weapons": (84990, 866304), "World": (273786, 16558176),
}

LAB_EVENT = "8ccc903e-9d02-4bd8-a02d-efc65a1cf45d"
# These descriptions are addressable by GUID but absent from Bank_GetEventList.
CHILDREN = {"27f642b4-ecf3-46da-9fae-1bce6dc38f27", "e0b6c945-bc5d-4dc0-a2f6-8038d723cc78"}


def metadata_prefix(stream, extent, size):
    """Validate the pinned layout before reading the project. Use an unbuffered file."""
    if stream.seek(0, 2) != size:
        raise ValueError("Unexpected bank size for Steam build 20243420")
    stream.seek(0)
    header = stream.read(36)
    if header[:20] != struct.pack("<4sI4s4sI", b"RIFF", size - 8, b"FEV ", b"FMT ", 8):
        raise ValueError("Invalid FEV header")
    project_size = extent - 36 - (8 if size > extent else 0)
    if header[28:] != struct.pack("<4sI", b"LIST", project_size):
        raise ValueError("Invalid FEV project length")
    snd = b""
    if size > extent:  # All except Master.strings
        stream.seek(extent - 8)
        snd = stream.read(8)
        if snd != struct.pack("<4sI", b"SND ", size - extent):
            raise ValueError("Invalid or missing SND header")
        stream.seek(36)
    project = stream.read(project_size)
    if not project.startswith(b"PROJ") or len(project) != project_size:
        raise ValueError("Invalid FEV project")
    return header + project + snd


# FMOD_STUDIO_BANK_INFO, 64-bit ABI. FMOD reads through these callbacks, never a filename.
Ptr, UInt, Int = c.c_void_p, c.c_uint32, c.c_int
Open = c.CFUNCTYPE(Int, Ptr, c.POINTER(UInt), c.POINTER(Ptr), Ptr)
Close = c.CFUNCTYPE(Int, Ptr, Ptr)
Read = c.CFUNCTYPE(Int, Ptr, Ptr, UInt, c.POINTER(UInt), Ptr)
Seek = c.CFUNCTYPE(Int, Ptr, UInt, Ptr)


class BankInfo(c.Structure):
    _fields_ = [("size", Int), ("user", Ptr), ("length", Int), ("open", Open),
                ("close", Close), ("read", Read), ("seek", Seek)]


class Parameter(c.Structure):
    _fields_ = [("name", c.c_char_p), ("id", UInt * 2), ("minimum", c.c_float),
                ("maximum", c.c_float), ("default", c.c_float), ("type", Int), ("flags", UInt)]


class MetadataBank:
    def __init__(self, path):
        with path.open("rb", buffering=0) as stream:
            extent, self.size = BANKS[path.stem]
            self.data = metadata_prefix(stream, extent, self.size)
        self.blocked_sample_requests = 0
        self.positions = {}
        self.serial = 0
        self.info = BankInfo(c.sizeof(BankInfo), None, 0, Open(self.open), Close(self.close),
                             Read(self.read), Seek(self.seek))

    def open(self, name, size, handle, user):
        self.serial += 1
        self.positions[self.serial] = 0
        size[0], handle[0] = self.size, self.serial
        return 0

    def close(self, handle, user):
        self.positions.pop(handle, None)
        return 0

    def read(self, handle, dest, size, count, user):
        pos = self.positions[handle]
        if len(self.data) <= pos < self.size and size:
            self.blocked_sample_requests += 1
        part = self.data[pos:pos + size]
        c.memmove(dest, part, len(part))
        count[0] = len(part)
        self.positions[handle] += len(part)
        return 0 if len(part) == size else 16  # FMOD_ERR_FILE_EOF

    def seek(self, handle, pos, user):
        self.positions[handle] = pos
        return 0


def call(dll, name, *args):
    result = getattr(dll, "FMOD_Studio_" + name)(*args)
    if result:
        raise RuntimeError(f"{name}: FMOD_RESULT={result}")


def get(dll, name, handle, *args, kind=Int):
    value = kind()
    call(dll, name, handle, *args, c.byref(value))
    return value.value


def event_id(dll, handle):
    guid = (c.c_ubyte * 16)()
    call(dll, "EventDescription_GetID", handle, guid)
    return str(uuid.UUID(bytes_le=bytes(guid)))


@contextmanager
def session(data, *, dsp_frames=None, require_no_sample_requests=False):
    dll_path = data / "Plugins/x86_64/fmodstudio.dll"
    if hashlib.sha256(dll_path.read_bytes()).hexdigest() != "faf2fa21c8ec964a0e71a387a868f3c8ac2e39f549ed05504aba097987fb4c7c":
        raise ValueError("Expected the FMOD Studio DLL from Steam build 20243420")
    if c.sizeof(Ptr) != 8 or c.sizeof(Parameter) != 40:
        raise ValueError("Requires the 64-bit FMOD 2.01 ABI")
    dll = c.WinDLL(str(dll_path.resolve()))

    files = sorted((data / "StreamingAssets").rglob("*.bank"),
                   key=lambda p: (p.name != "Master.bank", p.name != "Master.strings.bank", p.name))
    if len(files) != 15 or {p.stem for p in files} != BANKS.keys():
        raise ValueError(f"Expected 15 banks, found {len(files)}")
    # Keep all callback objects alive until System_Release returns.
    banks = [MetadataBank(path) for path in files]
    studio = Ptr()
    call(dll, "System_Create", c.byref(studio), 0x00020109)
    try:
        core = Ptr(get(dll, "System_GetCoreSystem", studio, kind=Ptr))
        if dll.FMOD_System_SetOutput(core, 4):  # NOSOUND_NRT
            raise RuntimeError("Cannot select non-realtime silent output")
        if dsp_frames is not None:  # Fixed clock for the separate transport tests.
            if dll.FMOD_System_SetSoftwareFormat(core, 48000, 3, 0) or dll.FMOD_System_SetDSPBufferSize(core, dsp_frames, 4):
                raise RuntimeError("Cannot configure the silent transport clock")
        # Synchronous mode. The caller decides whether to advance the clock.
        call(dll, "System_Initialize", studio, 32, 4 | 16, 1 | 2, None)
        handles = [Ptr(get(dll, "System_LoadBankCustom", studio, c.byref(b.info), 0, kind=Ptr)) for b in banks]
        listed = set()
        for bank in handles:
            count = get(dll, "Bank_GetEventCount", bank)
            if count:
                events = (Ptr * count)()
                if get(dll, "Bank_GetEventList", bank, events, count) != count:
                    raise ValueError("Incomplete FMOD bank event list")
                listed.update(event_id(dll, Ptr(h)) for h in events)
        if len(listed) != 503 or listed & CHILDREN:
            raise ValueError(f"Expected 503 listed descriptions, found {len(listed)}")
        result = {}
        # The strings bank omits two anonymous child descriptions. Resolve both by GUID.
        for guid in sorted(listed | CHILDREN):
            raw = (c.c_ubyte * 16).from_buffer_copy(uuid.UUID(guid).bytes_le)
            handle = Ptr(get(dll, "System_GetEventByID", studio, raw, kind=Ptr))
            if event_id(dll, handle) != guid:
                raise ValueError(f"GUID did not round trip: {guid}")
            result[guid] = handle
        yield dll, studio, result
    finally:
        call(dll, "System_Release", studio)
    if require_no_sample_requests and any(b.blocked_sample_requests for b in banks):
        raise ValueError("FMOD tried to read a sample outside the metadata range")


def descriptions(data):
    def describe(handle, named):
        path = c.create_string_buffer(1024)
        result = dll.FMOD_Studio_EventDescription_GetPath(handle, path, len(path), c.byref(Int()))
        if result != (0 if named else 74):  # Anonymous child events have no path.
            raise ValueError(f"GetPath returned {result} for {event_id(dll, handle)}")
        row = {"path": path.value.decode(), "pathResult": result, "lengthMs": get(dll, "EventDescription_GetLength", handle)}
        for field in ("IsOneshot", "Is3D", "IsSnapshot", "IsStream", "HasCue", "IsDopplerEnabled"):
            row[field] = bool(get(dll, "EventDescription_" + field, handle))
        params = []
        for index in range(get(dll, "EventDescription_GetParameterDescriptionCount", handle)):
            p = Parameter()
            call(dll, "EventDescription_GetParameterDescriptionByIndex", handle, index, c.byref(p))
            params.append(fields(p))
        row["parameters"] = params
        if get(dll, "EventDescription_GetSampleLoadingState", handle) != 1:  # UNLOADED
            raise ValueError("Unexpected sample load")
        return row

    with session(data, require_no_sample_requests=True) as (dll, _, handles):
        return {guid: describe(handle, guid not in CHILDREN) for guid, handle in handles.items()}


def fields(p):
    return [p.name.decode(), p.flags, p.type, p.minimum, p.maximum, p.default]


def parameter_trace(dll, studio, desc, instance, p):
    # Native IDs and port IDs are opaque. Round-trip each in its own runtime.
    pid = c.c_uint64.from_buffer_copy(p.id)
    name = p.name
    scope = "EventInstance" if instance else "System"
    handle = instance or studio

    def lookup(prefix, owner):
        result = []
        for kind, key in (("Name", name), ("ID", pid)):
            q = Parameter()
            code = getattr(dll, "FMOD_Studio_" + prefix + "_GetParameterDescriptionBy" + kind)(owner, key, c.byref(q))
            result.append(code)
            if not code:
                if bytes(q.id) != bytes(p.id):
                    raise ValueError(f"{prefix} {name!r} ID mismatch")
                result.append(fields(q))
        return result

    def read(prefix, owner):
        pair = []
        for kind, key in (("Name", name), ("ID", pid)):
            value, final = c.c_float(), c.c_float()
            code = getattr(dll, "FMOD_Studio_" + prefix + "_GetParameterBy" + kind)(
                owner, key, c.byref(value), c.byref(final))
            pair.append([code] if code else [code, value.value, final.value])
        if pair[0] != pair[1]:
            raise ValueError(f"{prefix} {name!r} getters disagree: {pair}")
        return pair[0]

    def write(prefix, owner, by_name, value):
        kind, key = ("Name", name) if by_name else ("ID", pid)
        return getattr(dll, "FMOD_Studio_" + prefix + "_SetParameterBy" + kind)(owner, key, c.c_float(value), 1)

    row = {"system": lookup("System", studio), "initial": read(scope, handle)}
    if instance:
        row["event"] = lookup("EventDescription", desc)
    # Cross both boundaries, include a fractional input for discrete parameters,
    # then restore each default so every probe starts on the same settings.
    steps = []
    for i, value in enumerate((p.minimum - 1, p.maximum + 1, p.minimum, p.maximum, p.minimum + 0.75, p.default)):
        step = [write(scope, handle, i % 2, value), read(scope, handle)]
        if instance and p.flags & 4:
            # A rejected event write must also leave the system value intact.
            step.append(read("System", studio))
        steps.append(step)
    row["writes"] = steps
    if instance:
        # An event can expose a global read-only. The system can write it, but
        # neither an existing nor a fresh instance has seen an update yet.
        other = p.minimum if p.default == p.maximum else p.maximum
        code = write("System", studio, False, other)
        row["cross"] = [code, read("System", studio), read(scope, handle)]
        if p.flags & 4:
            fresh = Ptr(get(dll, "EventDescription_CreateInstance", desc, kind=Ptr))
            try:
                row["cross"].append(read(scope, fresh))
            finally:
                call(dll, "EventInstance_Release", fresh)
        row["restore"] = [write("System", studio, True, p.default), read("System", studio)]
    return row


def instances(data):
    """Separate metadata-only session. Never start an instance or advance the clock."""
    with session(data, require_no_sample_requests=True) as (dll, studio, handles):
        count = get(dll, "System_GetParameterDescriptionCount", studio)
        globals_ = (Parameter * count)()
        if count != 14 or get(dll, "System_GetParameterDescriptionList", studio, globals_, count) != count:
            raise ValueError("Expected 14 global parameters")
        system = {p.name.decode(): parameter_trace(dll, studio, None, None, p) for p in globals_}
        if len(system) != count:
            raise ValueError("Duplicate global parameter name")
        rows = {"system": system}
        for guid, desc in handles.items():
            if get(dll, "EventDescription_GetSampleLoadingState", desc) != 1:
                raise ValueError(f"Unexpected sample load before {guid}")
            instance = Ptr(get(dll, "EventDescription_CreateInstance", desc, kind=Ptr))
            try:
                row = rows[guid] = {}
                for fn in ("GetPlaybackState", "GetTimelinePosition", "GetPaused", "IsVirtual"):
                    row[fn] = get(dll, "EventInstance_" + fn, instance)
                for index in range(get(dll, "EventDescription_GetParameterDescriptionCount", desc)):
                    p = Parameter()
                    call(dll, "EventDescription_GetParameterDescriptionByIndex", desc, index, c.byref(p))
                    row[f"{index} {p.name.decode()}"] = parameter_trace(dll, studio, desc, instance, p)
                if guid == LAB_EVENT:  # A global that this event does not expose.
                    p = Parameter()
                    call(dll, "System_GetParameterDescriptionByName", studio, b"VoicePitch", c.byref(p))
                    row["unrelated"] = parameter_trace(dll, studio, desc, instance, p)
            finally:
                call(dll, "EventInstance_Release", instance)
            if get(dll, "EventDescription_GetSampleLoadingState", desc) != 1:
                raise ValueError(f"Unexpected sample load after {guid}")
        return rows


def parameter_updates(data):
    """Advance only the unstarted LAB event. No playback or sample payloads."""
    with session(data, require_no_sample_requests=True) as (dll, studio, handles):
        desc = handles[LAB_EVENT]
        instance = Ptr(get(dll, "EventDescription_CreateInstance", desc, kind=Ptr))

        def read(scope, owner, name):
            user, final = c.c_float(), c.c_float()
            call(dll, scope + "_GetParameterByName", owner, name, c.byref(user), c.byref(final))
            return [user.value, final.value]

        def observe():
            if get(dll, "EventInstance_GetPlaybackState", instance) != 2:
                raise ValueError("Unstarted event did not stay stopped")
            return [read("System", studio, b"ElsterHealth"), read("EventInstance", instance, b"ElsterHealth"),
                    read("EventInstance", instance, b"Chimera")]

        try:
            steps = [observe()]
            for health, chimera in ((50.75, 0.75), (50, 1), (100, 0)):
                call(dll, "System_SetParameterByName", studio, b"ElsterHealth", c.c_float(health), 1)
                call(dll, "EventInstance_SetParameterByName", instance, b"Chimera", c.c_float(chimera), 1)
                steps.append(observe())
                call(dll, "System_Update", studio)
                if get(dll, "EventDescription_GetSampleLoadingState", desc) != 3:  # LOADED, no sample requests
                    raise ValueError("Unexpected loading state for the update probe")
                steps.append(observe())
            return steps
        finally:
            call(dll, "EventInstance_Release", instance)
