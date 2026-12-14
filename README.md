# nx-mcp — let Claude model parts in Siemens NX

**English** · [Русский](README.ru.md)

Describe a part in plain words, and Claude builds it in **your running Siemens NX**, feature by feature,
while you watch. You get an ordinary parametric NX model: a real feature tree with sketches and
expressions that you can keep editing by hand.

<table>
<tr>
<td><img src="docs/images/demo-flange.png" alt="Flange with bolt holes, keyway, fillet and chamfers built by Claude in NX" width="400"></td>
<td><img src="docs/images/demo-enclosure.png" alt="Shelled enclosure with rounded corners, holes, windows and a boss built by Claude in NX" width="400"></td>
</tr>
<tr>
<td align="center">Flange: revolve, 6 bolt holes in a pattern, keyway, fillet, chamfers</td>
<td align="center">Enclosure: shell, rounded corners, hole pattern, mirrored windows, boss</td>
</tr>
</table>

## Showcase: a bicycle pedal from one sentence

The whole request was: *"Make a model of a bicycle pedal. A detailed one."* No sketch, no dimensions.
Claude chose the design (an alloy flat pedal), worked out the sizes and built it in NX while we watched.

<img src="docs/images/showcase-pedal.png" alt="Flat bicycle pedal with 24 pins, threaded spindle and hex flats, built by Claude in NX" width="820">

<table>
<tr>
<td><img src="docs/images/showcase-pedal-exploded.png" alt="Exploded view of the pedal: spindle, bushing, body, washer, nut and dust cap along the axis" width="400"></td>
<td><img src="docs/images/showcase-pedal-bottom.png" alt="Pedal from below: concave platform, pins and the red dust cap" width="400"></td>
</tr>
<tr>
<td align="center">Exploded view: spindle, bushing, body, washer, M8 nut, dust cap</td>
<td align="center">From below: concave platform, pins on both sides, dust cap with a hex socket</td>
</tr>
</table>

What came out, as an ordinary parametric NX part:

* **Body**: 100 × 100 × 18 mm platform, 1.2 mm concave on both sides, four lightening windows,
  spindle tube blended into the platform, every sharp edge broken with R1 (133 edges, picked by the
  angle between faces)
* **24 pins**, 12 per side, each with a chamfer and a hex socket
* **Spindle** with a modelled 9/16"-20 thread, 15 mm wrench flats, an 8 mm hex socket and an M8×1 thread for the lock nut
* **Bushing, washer, M8 nut** with a modelled internal thread and 30° chamfers, **dust cap**
* Main sizes are NX expressions (`PW`, `PL`, `PT`, `win_w`…); no two parts overlap (checked, not eyeballed)

Two follow-up messages finished it:

> *"Make an exploded view so a screenshot shows every part."*

Claude saved a copy of the part, moved the parts apart along the spindle axis and drew a centre line.
The assembled model stayed as it was.

> *"Why is there no thread on the other end, where the nut is? And none in the nut?"*

Claude said it had left them plain, cut M8×1 threads on the spindle and in the nut, then found that the
thread run-outs overlapped by about 2 mm³ and lengthened the threads until the parts only touched.

## What you can ask for

> *"Make a flange: Ø100 mm, 12 mm thick, a hub Ø50 × 40 mm with a Ø30 bore, six Ø10 bolt holes on a
> Ø75 circle, an 8 mm keyway, a 4 mm fillet at the hub and 1.5 mm chamfers. Show me a screenshot and tell me the steel mass."*

> *"Open bracket.prt, make the wall 3 mm instead of 2 and export it to STEP."*

> *"Make the number of bolt holes a parameter and set it to 8."*

Claude plans the part, calls the NX tools, checks volume and size after every step, takes screenshots and
fixes its own mistakes with undo.

## What it can do

| | |
|---|---|
| **Parts** | create, open, save, close; export to STEP, Parasolid (.x_t) and STL |
| **Sketches** | lines, polylines, rectangles, circles, arcs, polygons, slots, on any plane or on a face of the part. Sketches come out **fully constrained**, the way an engineer draws them: horizontal/vertical, tangent, equal and on-axis constraints, sizes on each shape and positions dimensioned from the nearest reference (the origin, an edge of the face projected into the sketch, or a neighbouring shape) |
| **Features** | extrude (with draft), revolve, block / cylinder / sphere, **booleans** (unite, subtract, intersect), fillets, chamfers, shell, circular and linear patterns, mirror |
| **Parameters** | NX expressions: change `L = 80` and the model updates |
| **Checking** | volume, area, mass, centre of gravity, bounding box, list of edges and faces, screenshots from any side |
| **Moldability** | injection-moulding check in under a second: draft of every face against the pull direction, undercuts, faces crossing the parting line, thin and thick walls; NX's Draft Analysis colours are shown on the model |
| **Display** | colours, transparency, hide and show |
| **Editing** | undo, delete, suppress and rename features |
| **Anything else** | Claude can run its own NX Open C# code inside NX and look up the NX API docs installed with NX |

## What you need

* Windows with **Siemens NX 2506** (other recent versions will probably work too)
* **[Claude Code](https://claude.com/claude-code)** (terminal, desktop app or IDE). Other MCP clients such as Claude Desktop work as well
* **[Python 3.10 or newer](https://www.python.org/downloads/)**. When installing it, tick *"Add python.exe to PATH"*

No Visual Studio or other developer tools needed.

## Installation

1. **Download** this repository: the green **Code** button → **Download ZIP**, then unzip it somewhere
   permanent, e.g. `Documents\nx-mcp`. Or, with git:
   ```
   git clone https://github.com/Radeyun/nx-mcp.git
   ```
2. **Double-click `install.cmd`.** It finds NX and Python, sets everything up and tells you what it did.
   It installs nothing outside this folder, except two settings: the `UGII_USER_DIR` user
   variable, which makes NX load the add-in at startup, and the `nx` server entry in Claude Code.
3. **Restart NX.** The status bar at the bottom shows **"NX MCP ready"**.
4. **Start a new Claude session** and say *"check NX status"*. Claude should answer with your NX version.

Your parts are saved to `Documents\NX_MCP` unless you give Claude another folder.

To update later: download the new version (or `git pull`), run `install.cmd` again and restart NX.

## Tips

* **Ask for parameters.** "Make the length a parameter L" gives you NX expressions you can change later.
* **Ask for screenshots.** Claude sees them too and uses them to check its work.
* **It's your NX.** You can rotate the view, inspect, or fix something by hand at any time. Tell Claude what you changed.
* Claude asks before overwriting or closing your files.
* NX forgets the undo history when a part is saved. After a save, Claude fixes mistakes by editing or deleting features instead.

## Troubleshooting

| Problem | What to do |
|---|---|
| Claude says **NX is not connected** | Start NX and look for "NX MCP ready" in the status bar. If it isn't there: in NX, File → Execute → NX Open (Ctrl+U) → `nx_user\startup\NxMcpHost.dll` |
| `install.cmd` says **Python was not found** | Install Python from python.org with "Add python.exe to PATH" ticked, then run it again |
| `install.cmd` says **NX was not found** | NX is installed elsewhere: `install.cmd -NxRoot "D:\Siemens\NX2506"` |
| Claude doesn't have the `nx_…` tools | Start a *new* Claude session after installing |
| You moved the folder | Run `install.cmd` again and restart NX |
| `UGII_USER_DIR` is already used by another NX add-on | The installer leaves it alone. Load the DLL with Ctrl+U each time instead |
| Something else | Read the log at `%USERPROFILE%\.nxmcp\host.log` |

## Uninstall

Run `powershell -ExecutionPolicy Bypass -File uninstall.ps1`, restart NX, and delete the folder.

## How it works and is it safe

```
Claude ──MCP──> Python server (.venv) ──local connection──> add-in inside NX ──NX Open──> your model
```

The add-in listens only on `127.0.0.1` (your own computer) and accepts commands only with a random
password that changes every time NX starts. Nothing is downloaded or sent anywhere by the add-in.
Claude sees what the tools return, such as part names, dimensions and screenshots, like anything
else you share with Claude.

Every step is a separate NX undo step, and a failed step is rolled back automatically.

## For developers

See [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md): architecture, adding a new operation without restarting NX
(the operations are C# files compiled inside NX), the command-line client, and the NX 2506 API quirks we found.

## Credits

Inspired by [DreamEnding/NX_MCP](https://github.com/DreamEnding/NX_MCP). It got the idea of a sidecar plus an
in-process bridge right; this project rewrites it to cover booleans, revolve, fillets, patterns, measuring and screenshots.

Not affiliated with or endorsed by Siemens. Siemens and NX are trademarks of Siemens.
