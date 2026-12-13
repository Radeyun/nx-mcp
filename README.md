# nx-mcp — MCP server for live modelling in Siemens NX 2506

```
Claude ──MCP stdio──> sidecar (Python, nxmcp.server) ──TCP 127.0.0.1 + token──> NxMcpHost.dll (inside NX)
                                                                                  └─ ops\*.cs compiled at runtime
```

## Layout

| Path | What |
|---|---|
| `host\NxMcpHost.cs`, `host\build.ps1` | NX add-in: loopback server, UI-thread marshalling, undo marks, op compiler, `exec` |
| `ops\*.cs` | All operations (`[Op]` static methods). Hot-reloaded with `nx_reload` |
| `nx_user\startup\` | `NxMcpHost.dll` + `nxmcp.json` (ops_dir, state_dir, default_dir) |
| `sidecar\nxmcp\server.py` | 29 MCP tools |
| `sidecar\nxmcp\client.py` | TCP client; CLI: `python -m nxmcp.client <op> '<json>'` |
| `sidecar\nxmcp\apidocs.py` | Offline search in NX's `NXOpen*.xml` docs |

State: `%USERPROFILE%\.nxmcp` — `bridge.json` (port + token, rewritten at each start), `host.log`,
`build\` (compiled ops), `screenshots\`.

## Requirements

* Siemens NX 2506 (NX Open .NET; other versions likely work after adjusting `build.ps1`), Windows.
* .NET Framework 4.x `csc.exe` (ships with Windows) — no Visual Studio needed.
* Python 3.10+.

## Install

Paths below assume the repo is cloned to `C:\tools\nx-mcp`; otherwise change `ops_dir` in
`nx_user\startup\nxmcp.json` and the paths in the commands.

1. `python -m venv .venv; .venv\Scripts\pip install -e .\sidecar`
2. `host\build.ps1` (NX closed or the old DLL renamed: NX locks it).
3. User env `UGII_USER_DIR=C:\tools\nx-mcp\nx_user` → loads at NX start. Or Ctrl+U on the DLL.
4. `claude mcp add nx -s user -e NXMCP_STATE_DIR=%USERPROFILE%\.nxmcp -- C:\tools\nx-mcp\.venv\Scripts\python.exe -m nxmcp.server`

## Adding an operation

```csharp
public static partial class Ops {
    [Op(Doc = "What it does")]                       // Undo = true by default
    public static object my_op(Ctx c, Dictionary<string, object> p) {
        Part part = H.Work();
        double r = P.ReqNum(p, "radius");
        ...
        return H.Result(c, feature, P.Str(p, "name"));
    }
}
```

Then `nx_reload` and either call it through `nx_execute` / the CLI, or add a tool in `server.py`
(restart the Claude session to see new tools). C# 5 only (CodeDom compiler).

## NX 2506 quirks found while testing

* `ShellBuilder.Body` must be set even when faces are removed ("Invalid shell data").
* `Axes.CreateAxis(Point3d, Vector3d)` crashes `RevolveBuilder.CommitFeature`; build the axis from a
  `Point` and a `Direction` (`H.Axis`).
* Pattern-feature mirror refuses plain extrudes; `MirrorFeatureBuilder` works.
* NX drops undo marks on save: `undo` after a save returns `NOTHING_TO_UNDO`.
* `NXOpen.Frame` exists, so the ops frame class is `PlaneFrame`.
