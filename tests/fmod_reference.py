"""Read public event descriptions with the installed 64-bit FMOD Studio 2.01.09."""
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
        part = self.data[pos:pos + size]
        c.memmove(dest, part, len(part))
        count[0] = len(part)
        self.positions[handle] += len(part)
        return 0 if len(part) == size else 16  # FMOD_ERR_FILE_EOF

    def seek(self, handle, pos, user):
        self.positions[handle] = pos
        return 0


def descriptions(data):
    dll_path = data / "Plugins/x86_64/fmodstudio.dll"
    if hashlib.sha256(dll_path.read_bytes()).hexdigest() != "faf2fa21c8ec964a0e71a387a868f3c8ac2e39f549ed05504aba097987fb4c7c":
        raise ValueError("Expected the FMOD Studio DLL from Steam build 20243420")
    if c.sizeof(Ptr) != 8 or c.sizeof(Parameter) != 40:
        raise ValueError("Requires the 64-bit FMOD 2.01 ABI")
    dll = c.WinDLL(str(dll_path.resolve()))

    def call(name, *args):
        result = getattr(dll, "FMOD_Studio_" + name)(*args)
        if result:
            raise RuntimeError(f"{name}: FMOD_RESULT={result}")

    def get(name, handle, *args, kind=Int):
        value = kind()
        call(name, handle, *args, c.byref(value))
        return value.value

    def event_id(handle):
        guid = (c.c_ubyte * 16)()
        call("EventDescription_GetID", handle, guid)
        return str(uuid.UUID(bytes_le=bytes(guid)))

    def describe(handle, named):
        path = c.create_string_buffer(1024)
        result = dll.FMOD_Studio_EventDescription_GetPath(handle, path, len(path), c.byref(Int()))
        if result != (0 if named else 74):  # Anonymous child events have no path.
            raise ValueError(f"GetPath returned {result} for {event_id(handle)}")
        row = {"path": path.value.decode(), "pathResult": result, "lengthMs": get("EventDescription_GetLength", handle)}
        for field in ("IsOneshot", "Is3D", "IsSnapshot", "IsStream", "HasCue", "IsDopplerEnabled"):
            row[field] = bool(get("EventDescription_" + field, handle))
        params = []
        for index in range(get("EventDescription_GetParameterDescriptionCount", handle)):
            p = Parameter()
            call("EventDescription_GetParameterDescriptionByIndex", handle, index, c.byref(p))
            params.append([p.name.decode(), p.flags, p.type, p.minimum, p.maximum, p.default])
        row["parameters"] = params
        if get("EventDescription_GetSampleLoadingState", handle) != 1:  # UNLOADED
            raise ValueError("Unexpected sample load")
        return row

    files = sorted((data / "StreamingAssets").rglob("*.bank"),
                   key=lambda p: (p.name != "Master.bank", p.name != "Master.strings.bank", p.name))
    if len(files) != 15 or {p.stem for p in files} != BANKS.keys():
        raise ValueError(f"Expected 15 banks, found {len(files)}")
    # Keep all callback objects alive until System_Release returns.
    banks = [MetadataBank(path) for path in files]
    studio = Ptr()
    call("System_Create", c.byref(studio), 0x00020109)
    try:
        core = Ptr(get("System_GetCoreSystem", studio, kind=Ptr))
        if dll.FMOD_System_SetOutput(core, 4):  # NOSOUND_NRT
            raise RuntimeError("Cannot select non-realtime silent output")
        # Synchronous updates. No update, instance creation, sample load or playback calls.
        call("System_Initialize", studio, 32, 4 | 16, 1 | 2, None)
        handles = [Ptr(get("System_LoadBankCustom", studio, c.byref(b.info), 0, kind=Ptr)) for b in banks]
        listed = set()
        for bank in handles:
            count = get("Bank_GetEventCount", bank)
            if count:
                events = (Ptr * count)()
                if get("Bank_GetEventList", bank, events, count) != count:
                    raise ValueError("Incomplete FMOD bank event list")
                listed.update(event_id(Ptr(h)) for h in events)
        if len(listed) != 503 or listed & CHILDREN:
            raise ValueError(f"Expected 503 listed descriptions, found {len(listed)}")
        result = {}
        # The strings bank omits two anonymous child descriptions. Resolve both by GUID.
        for guid in sorted(listed | CHILDREN):
            raw = (c.c_ubyte * 16).from_buffer_copy(uuid.UUID(guid).bytes_le)
            handle = Ptr(get("System_GetEventByID", studio, raw, kind=Ptr))
            if event_id(handle) != guid:
                raise ValueError(f"GUID did not round trip: {guid}")
            result[guid] = describe(handle, guid in listed)
        return result
    finally:
        call("System_Release", studio)
