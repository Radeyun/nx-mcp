# nx-mcp for developers

## Architecture

```
Claude ──MCP stdio──> sidecar (Python, nxmcp.server) ──TCP 127.0.0.1 + token──> NxMcpHost.dll (inside NX)
                                                                                  └─ ops\*.cs compiled at runtime
```

* **Host** (`host\NxMcpHost.cs`): an NX Open .NET add-in. A background thread owns a loopback TCP listener
  (random port, 256-bit token, one JSON line per request and response). Calls are marshalled to NX's UI
  thread; every mutating call gets a visible undo mark and is rolled back if it throws
  (`execution_state`: `rolled_back` / `unknown` / `not_started`).
* **Operations** (`ops\*.cs`): compiled by the host at startup and on `reload` with the .NET Framework C#
  compiler (CodeDom, **C# 5 only**: no `$""`, `?.`, expression-bodied members, `out var`, `nameof`).
  Editing them needs no NX restart.
* **Sidecar** (`sidecar\nxmcp`): the MCP server (`server.py`, 30 tools), the TCP client (`client.py`) and an
  offline search over the `NXOpen*.xml` docs that ship with NX (`apidocs.py`).

## Layout

| Path | What |
|---|---|
| `host\NxMcpHost.cs`, `host\build.ps1` | Add-in: loopback server, UI-thread marshalling, undo marks, op compiler, `exec` |
| `ops\*.cs` | All operations (`[Op]` static methods), hot-reloaded with `nx_reload` |
| `ops\Sketching.cs` | Shape builder and the sketch solver: constraints, dimension placement, edge projection, formula binding |
| `ops\MoldOps.cs` | `mold_check`: faceted draft analysis, undercut and wall-thickness rays, NX Draft Analysis display |
| `nx_user\startup\` | `NxMcpHost.dll` (built by the installer) and `nxmcp.json` |
| `sidecar\nxmcp\server.py` | MCP tools |
| `sidecar\nxmcp\client.py` | TCP client; CLI: `python -m nxmcp.client <op> '<json>'` |
| `sidecar\nxmcp\apidocs.py` | Offline NX Open API search |
| `install.ps1`, `install.cmd`, `uninstall.ps1` | Setup |

`nxmcp.json` keys: `ops_dir`, `state_dir`, `default_dir`. Relative paths are taken from the DLL's folder,
`%VARS%` are expanded, and the environment variables `NXMCP_OPS_DIR`, `NXMCP_STATE_DIR` and
`NXMCP_DEFAULT_DIR` override the file.

State: `%USERPROFILE%\.nxmcp` holds `bridge.json` (port and token, rewritten at each NX start), `host.log`,
`build\` (compiled operations) and `screenshots\`.

## Calling operations without Claude

```powershell
cd sidecar
..\.venv\Scripts\python.exe -m nxmcp.client ping
..\.venv\Scripts\python.exe -m nxmcp.client extrude '{"plane":"XY","shapes":[{"type":"rect","center":[0,0],"width":60,"height":40}],"distance":20}'
..\.venv\Scripts\python.exe -m nxmcp.client ops      # list operations and their docs
```

## Adding an operation

```csharp
public static partial class Ops {
    [Op(Doc = "What it does")]                       // Undo = true by default
    public static object my_op(Ctx c, Dictionary<string, object> p) {
        Part part = H.Work();
        double r = P.ReqNum(p, "radius");
        ...
        return H.Result(c, feature, P.Str(p, "name"));   // feature + all solids with bbox/volume
    }
}
```

Run `nx_reload` (or `python -m nxmcp.client reload`). The operation can then be called from the CLI or
`nx_execute`; to give Claude a dedicated tool, add it to `server.py` and start a new Claude session.

Useful helpers in `ops\Helpers.cs`: `H.Plane` (plane specs), `H.Edges` / `H.Faces` (geometric selection
specs), `H.Body`, `H.Feature`, `H.BBox`, `H.MassProps`, `H.Axis`, `H.Result`. Parameter readers are in
`P` (host): `Num`, `ReqNum`, `Expr`, `Str`, `Bool`, `List`, `Vec`.

Before writing NX Open code, check names and signatures with `nx_api_docs` or `python nxmcp\apidocs.py search <text>`.

## Changing the host

Run `install.ps1` again. It renames the DLL that NX keeps locked and builds a new one; restart NX to load it.

## NX 2506 quirks found while testing

* `ShellBuilder.Body` must be set even when faces are removed ("Invalid shell data").
* `Axes.CreateAxis(Point3d, Vector3d, …)` crashes `RevolveBuilder.CommitFeature` with a memory access
  violation; build the axis from a `Point` and a `Direction` (`H.Axis`).
* A pattern-feature mirror refuses plain extrudes ("Feature cannot be mirrored"); `MirrorFeatureBuilder` works.
* NX drops undo marks when a part is saved, opened or closed: `undo` afterwards returns `NOTHING_TO_UNDO`.
* `NXOpen.Frame` exists, so the ops frame class is called `PlaneFrame`.
* Windows PowerShell blocks unsigned scripts by default: run them with `-ExecutionPolicy Bypass` (as `install.cmd` does).
* `UF_MODL_ask_face_data` already returns the outward normal of a planar face; its `norm_dir` is the sense
  relative to the surface, not a correction. `H.Describe` verifies the direction by point containment.

## Sketch constraints (`ops\Sketching.cs`)

* The sketch's own datum CSYS is the feature `SKETCH(n:1B)`; `UF.Modl.AskDatumCsysComponents` gives its axes
  and origin point. Linear dimensions from the origin **point** work; dimensions to a datum axis fail
  ("Invalid object type"), point-on-curve and collinear constraints to the axes work.
* `Sketch.CalculateStatus()/GetStatus(out dof)` is unreliable for the degrees of freedom, so the solver counts
  them itself (line 4, arc 5, circle 3, minus each accepted constraint). A constraint or dimension that makes
  the status `OverConstrained` is deleted again (`Sketch.DeleteObjects`), so results are never over-constrained.
* Angular dimensions ignore the help points: NX measures the sector it likes. `AngleToU` uses
  `MinorAngularDim`, accepts the angle or its supplement, and binds formulas accordingly.
* Projected edges: `SketchProjectBuilder` with an edge-dumb rule, then converted to reference curves;
  `SectionOf` uses only the curves the call drew, so references and construction circles never enter a profile.

## Mold check (`ops\MoldOps.cs`)

One `UF_FACET` pass (about 5000 triangles for a small part, ~40 ms) gives the draft of every facet,
`asin(n · pull)`. Undercuts: a ray from a sample of each face's facets along its demold direction (`TraceARay`);
a hit means the steel cannot leave. Wall thickness: a ray into the material (thin walls) and an inscribed sphere
at its midpoint against all facets (thick spots such as solid bosses). The whole check runs in about 0.1 s.
`DraftAnalysisBuilder` created from the API has black colours: they are set explicitly, and the work view is
switched to the Face Analysis rendering style.
