# SIGNALIS Unity room gate

The `unity` command imports completed captures. It never launches the retail
player, edits the installation or writes PlayerPrefs. A Unity development
project with a route driver is needed to record new references. Importing
Radical output as a reference would invalidate the comparison.

## Record and import

Include [UnityRoomCapture.cs](UnityRoomCapture.cs) in the development project.
Once the route driver has reached the intended scene, room and overlay, call
`StartCoroutine(UnityRoomCapture.Record(portRoot, caseName, roomEnv, menu, player))`
on the frame to sample. Pass the active Character Root transform whenever
`roomEnv` is nonempty, or null for a roomless case such as title.
Use the observed room and menu identifiers from the route driver
in the same format as `room_suite.py list --json`. Use empty strings when absent.
The recorder samples at end of frame with a 960×544 backbuffer. It expects
one active player rig. It does not drive gameplay, configure audio or launch
processes.

The recorder writes `work/unity-oracle/incoming/<case>/` with a PNG, a
`capture.json` manifest and, for rooms and overlays, `bodypose.txt`.
The manifest also records the scaled and unscaled simulation clocks, elapsed
wall time, and the main camera pose when available. The random state is
recorded as JSON when the build retains the Unity random state property. These
observations help separate a real-time wait or camera shake from a rendering
error. Recording does not draw a random number or reset the generator. For a
controlled comparison with a fixed-step Radical run, have the development
driver call `UnityEngine.Random.InitState(0x5eed)` before the first scene
uses randomness. Keep this capture separate from unseeded references. A
matching seed alone cannot ensure the same sequence of calls.

For a paired replay, record the four Unity random state words before scene
setup and before the first draw. Set `RADICAL_INITIAL_RANDOM_STATE` for that
one PC run to the four unsigned words in order, each written as eight hex
digits and separated by commas. The room suite records this input in the
case metrics. Clear the variable before running another route. Each reference
process can have a different initial state. Never substitute the state from
the screenshot frame. Rendering may itself advance the generator, so compare
states at the same point in the frame.

For a series of paired runs, pass `--replay-traces work/unity-oracle/traces`
to the PC command with `--capture-hz` and `--unity-update-frame`. Supply a
separate `<case>/trace.jsonl` from each recorded process. The route driver
must log the initial state and every Update through the end of the run,
including any tail frames. A screenshot manifest alone cannot supply this
history. The first two rows of a trace might look like this

```jsonl
{"phase":"setup","frame":0,"rng":["00000001","00000002","00000003","00000004"]}
{"phase":"update","frame":1,"unscaled":0.02,"unscaledTime":0.02}
```

Record `Time.unscaledDeltaTime` and `Time.unscaledTime` in seconds. The
runner ignores `fixed` and `end` observations, writes the Update clock to
`clock.tsv` and supplies it via `RADICAL_UNSCALED_TRACE`. The simulation
still advances at the requested capture rate. Metrics include SHA-256
digests for the input log and clock. No later poses, random states or
animation choices are applied. Keep the unpaired suite as a separate control.

Import checks the manifest against the curated case and validates the images
and poses before publishing any selected case. Choose a fresh output directory
for a second baseline. An optional `--frames N` requires Unity frame N.
The gate requires `<case>/capture.json` and `<case>/screenshot.png` together.
A flat `<case>.png` or Radical `<case>/metrics.json` invalidates the reference.

```powershell
python -I tools/room_suite.py unity --cases title,res-music,rot-metro
```

## Measure Radical

Radio and Quick Radio draw a spectrum using the audio mixer. Keep
`StreamingAssets/Radio.bank` available even for muted runs. The room gate
flags failed radio clip loads because a missing spectrum can pass the
full-frame pixel thresholds.

If the reference driver sets `Time.captureFramerate` during its first Update,
use `--capture-hz` and `--unity-update-frame` together. Unity frame 200
corresponds to Radical shot 199. The runner enables the engine's
`RADICAL_FIXED_DT_AFTER_UPDATE` option and records state at startup and at
the requested shot. The gate checks the first Update started at time zero,
the frame counts agree and the Unity manifest names the requested frame.

```powershell
python -I tools/room_suite.py pc --cases title,res-music,rot-metro --frames 240 --capture-hz 60 --unity-update-frame 200 --out work/unity-oracle/pc-update
python -I tools/room_suite.py compare --gate --cases title,res-music,rot-metro --pc work/unity-oracle/pc-update --unity work/room-suite/unity --out work/unity-oracle/report-update
```

For a regular PC run, enable frame-end state detail at the same frame as the PC shot.
The state dump adds overhead. Keep it separate from performance measurements.

```powershell
$env:RADICAL_STATE_HASH = "1"
$env:RADICAL_STATE_HASH_DETAIL = "200"
$env:RADICAL_AUDIO = "null"
python -I tools/room_suite.py pc --cases title,res-music,rot-metro --frames 240 --shot-frame 200 --out work/unity-oracle/pc
Remove-Item Env:RADICAL_STATE_HASH,Env:RADICAL_STATE_HASH_DETAIL
python -I tools/room_suite.py compare --gate --cases title,res-music,rot-metro --pc work/unity-oracle/pc --unity work/room-suite/unity --out work/unity-oracle/report
```

Use `--vita <suite>` for a Vita capture, alone or alongside `--pc`. Both
platforms need `<case>/screenshot.png` and either a matching `bodypose.txt`
or frame detail in `<case>/run/state.tsv` or `<case>/state.tsv`. The Vita
runner does not automatically collect the pose sidecar. The gate checks each
platform's own shot frame. Align the gameplay timing in the route drivers.
For a multi-frame dump, provide a positive integer `shot_frame` in the per-case
metrics. With a single frame the report can infer it from the pose. If present,
`summary.json` and `metrics.json` must be readable and agree on the capture.
A BODYPOSE row contains frame, marker, player ID, bone, world position and
world quaternion in xyzw order, for example

```text
200 BODYPOSE 1 hips (0,0,0) (0,0,0,1)
```

[pose.py](pose.py) defines the eleven required bones and their aliases.
Character Root filtering excludes enemy rigs. Multiple players, incomplete
frames, duplicate bones and invalid quaternions fail the check.

## Interpret results

Exit code 0 means every selected case passed, 1 means a regression or missing
evidence, and 2 means a command or import error. Select the cases present
in the baseline explicitly when running a subset. The report includes
per-target absolute differences, per-bone deltas and the failure reasons.

The initial thresholds are provisional pending real Unity calibration.

| Option | Default | Measurement |
| --- | --- | --- |
| `--max-mae` | 8 | Mean absolute RGB channel error |
| `--max-pct-over-24` | 10 | Percent of pixels with any channel error above 24 |
| `--max-angle-deg` | 15 | Largest shortest-arc rotation error in degrees |
| `--max-position` | 0.25 | Largest world position error in Unity units |

The gate rejects frames with mean luminance below 3 and less than 0.1% of
pixels brighter than gray level 24. This allows for the dark title screen.
The static `bind_pose` check flags both arms within 45° of the lateral shoulder
axis with both elbows within 15° of straight. This includes Elster's A-pose
(about 36° from lateral and 7° of elbow bend). The narrower `t_pose` flag
requires both arms within 15° of lateral. Import and comparison reject either
bind pose. The per-bone comparison against Unity remains the authoritative
animation check and runs even when the static check flags a pose. The title
has no player pose check.

[snapshot.py](snapshot.py) provides a read-only context manager for checking
sandboxed PC runs. It compares the entire installation including
`SIGNALIS_Data/save`, LocalLow files, empty directories and the typed
PlayerPrefs tree before and after a run. It reports changes without
overwriting any concurrent save.

## Checking a sequence

For a driver that starts capture in Update, enable the same clock and
request all render indices in one replay. For example, Unity frames 60, 120
and 200 require `RADICAL_RENDER_SHOT=59,119,199`, `RADICAL_STATE_HASH=1`
and `RADICAL_STATE_HASH_DETAIL=0,59,119,199`. Use the route directory as
`$pc`. Each sample in the Unity sequence index needs `frame`, `file`, the
PNG's `sha256` and optionally `pose` naming that frame's BODYPOSE file.

```powershell
python -I tools/unity_oracle/sequence.py --unity $index --pc $pc
```

The JSON output includes both frame numbers, pixel errors, image digests
and all available bone deltas. A missing requested image, clock sample or
pose stops the comparison. This diagnostic keeps dark and transient frames
visible alongside the single-frame room gate.

## Comparing a stationary menu

For a screen that stays still apart from noise or flicker, compare several
native 960×544 PNGs from each renderer with Pillow and NumPy installed.
Match the menu, selected row, language, input prompts, and graphics settings
first. Keep the captures in separate folders under `work/`.

```powershell
$unity = Get-ChildItem work/settings/unity/*.png | Select-Object -ExpandProperty FullName
$pc = Get-ChildItem work/settings/pc/*-backbuffer.png | Select-Object -ExpandProperty FullName
python -I tools/unity_oracle/static_ui.py --unity $unity --target $pc --out work/settings/report
```

Choose a fresh output folder. The report compares the per-channel temporal
median of each sequence across the full frame, with no masking or resizing.
It also records each sample's error against the Unity median so a transient
defect remains visible in the results. Inspect the raw frames as well as
`diff.png`. Use the synchronized gate above for animated rooms and poses.

## Inspecting a randomly timed overlay

An enemy can flash a frequency hint at random. Keep the synchronized report.
For a separate check of how much the flash contributes, record the PC
backbuffers for the whole interval with `RADICAL_DRAW_LOG=1` and the same
capture rate. Use a Unity sequence index containing `route` (scene first)
and ordered `samples` with `scene`, `frame`, `file` and `sha256`. Inspect all
Unity samples independently of the PC images. In a separate JSON file set
`object` to the exact renderer name and `visible_by_sha256` to a mapping
from each Unity PNG digest to `true` or `false`. For example, `FrequencyHint`
is the large number across the screen. The small radio tuner is separate.

```powershell
python -I tools/unity_oracle/visibility.py --unity $index --pc $pc --review $observations --max-offset 60
```

The diagnostic retains the original file-number comparison. Unity samples
and Radical draw logs count the first player frame as 1. Radical backbuffer
files and state dumps count it as 0. Capture both indices, including the
file numbered one lower for each reference, to compare equal player times.
Where the draw state
differs, it also reports the nearest PC frame with the reviewed state within
the selected radius, preferring earlier frames for ties. Selection uses only
the draw log and time. Missing matches remain empty. These independent pairs
may be out of order and may show different text, movement or effects.
They cannot establish synchronized parity or replace the gate.
