"""NX MCP sidecar: MCP tools for modelling in a live Siemens NX session.

Each tool forwards to an operation of the NxMcpHost add-in running inside NX (see client.py).
Mutating operations are wrapped in an NX undo mark by the host and rolled back on failure.
"""

from __future__ import annotations

import asyncio
import json
from typing import Annotated, Any, Literal

from mcp.server.mcpserver import Image, MCPServer
from mcp.server.mcpserver.exceptions import ToolError
from pydantic import Field

from . import apidocs
from .client import NXError, call

Num = float | str  # a number or an NX expression such as "L/2"
Spec = dict[str, Any] | list[Any] | str

INSTRUCTIONS = """\
Live Siemens NX modelling. The user watches the model in NX while you work.
Workflow: nx_status -> nx_new_part / nx_open_part -> build -> check -> nx_save_part.
* Lengths are in the work part's units (nx_status.units). Angles in degrees.
* Any dimension may be an NX expression name or formula ("L", "T/2"). Create parameters
  with nx_expressions first for parametric models.
* Sketch planes: "XY" (u=X, v=Y, normal +Z), "XZ" (u=X, v=Z, normal -Y), "YZ" (u=Y, v=Z,
  normal +X), {"plane":"XY","offset":z}, {"origin":[..],"normal":[..],"u_axis":[..]},
  {"face": face-spec}. Turned parts: half-profile on "XZ" (u = radius, v = height), revolve about "Z".
* Every modelling tool returns all solids with bbox and volume: check them against what you
  expect. Use nx_screenshot every few features, nx_describe_body to find edges/faces.
* Sketches come out fully constrained like an engineer draws them: coincident/H/V/tangent/
  equal constraints, sizes per shape, positions from the NEAREST reference (sketch origin,
  projected edges of the sketch face, earlier shapes). Results list every dimension (name,
  value, what): change them with nx_expressions. Give shape values as expression formulas
  ("L", "W/2") to tie them to parameters. dof_left > 0 is reported as a warning.
* Edges/faces are chosen with geometric specs (see nx_blend), not fragile indices.
* Moldability / draft: nx_mold_check (seconds; also shows NX's Draft Analysis colours). Never
  write point-sampling snippets for this.
* A failed call is rolled back automatically. A wrong result: nx_undo(steps).
  NX clears its undo history on save/open/close: after nx_save_part fix forward instead
  (nx_features delete/suppress, nx_expressions).
* A boolean whose tool misses the target leaves a separate body and returns a warning: read
  "warnings" in every result. execution_state "unknown" means inspect (nx_model_info) before retrying.
* Anything not covered: nx_execute (C# NXOpen snippet; check names with nx_api_docs).
* Never overwrite, close or save over the user's files unless asked.
"""

mcp = MCPServer("nx", instructions=INSTRUCTIONS)


def _clean(d: dict[str, Any]) -> dict[str, Any]:
    return {k: v for k, v in d.items() if v is not None}


async def _call(method: str, params: dict[str, Any] | None = None, timeout: float = 600) -> Any:
    try:
        return await asyncio.to_thread(call, method, _clean(params or {}), timeout)
    except NXError as e:
        raise ToolError(json.dumps({"error": e.as_dict()}, ensure_ascii=False, indent=1)) from None


def _ro(title: str) -> dict[str, Any]:
    return {"title": title, "readOnlyHint": True, "destructiveHint": False, "openWorldHint": False}


def _rw(title: str, destructive: bool = False) -> dict[str, Any]:
    return {"title": title, "readOnlyHint": False, "destructiveHint": destructive, "openWorldHint": False}


# ============================================================================ session / files


@mcp.tool(annotations=_ro("Status"), structured_output=False)
async def nx_status() -> Any:
    """NX connection and session state: NX version, work part (path, units, modified), counts,
    host version and how many MCP steps can be undone. Call first."""
    try:
        host = await asyncio.to_thread(call, "ping", {}, 30)
    except NXError as e:
        return {"connected": False, **e.as_dict()}
    status = await _call("status")
    return {"connected": True, **status, "host": host}


@mcp.tool(annotations=_rw("New part"), structured_output=False)
async def nx_new_part(
    path: Annotated[str, Field(description="File path; relative paths go to the default folder (nx_status.default_dir). '.prt' is added.")],
    units: Literal["mm", "inch"] = "mm",
    overwrite: Annotated[bool, Field(description="Replace an existing file at path.")] = False,
) -> Any:
    """Create a new part from the NX model template, save it and make it the work part."""
    return await _call("new_part", {"path": path, "units": units, "overwrite": overwrite})


@mcp.tool(annotations=_rw("Open part"), structured_output=False)
async def nx_open_part(
    path: Annotated[str, Field(description="Part path, or the name of a part already open in NX.")],
) -> Any:
    """Open a part (or switch to an open one) and make it the displayed/work part."""
    return await _call("open_part", {"path": path})


@mcp.tool(annotations=_rw("Save part"), structured_output=False)
async def nx_save_part(
    save_as: Annotated[str | None, Field(description="Save a copy under this path instead of saving in place.")] = None,
    overwrite: bool = False,
) -> Any:
    """Save the work part (or save it as a new file)."""
    return await _call("save_part", {"save_as": save_as, "overwrite": overwrite})


@mcp.tool(annotations=_rw("Close part", destructive=True), structured_output=False)
async def nx_close_part(
    save: Annotated[bool, Field(description="true: save then close. false: close and DISCARD unsaved changes.")],
    part: Annotated[str | None, Field(description="Name/path of an open part; default the work part.")] = None,
) -> Any:
    """Close a part. Only when the user asked for it."""
    return await _call("close_part", {"save": save, "part": part})


@mcp.tool(annotations=_ro("List parts"), structured_output=False)
async def nx_list_parts() -> Any:
    """Parts open in the NX session (name, path, units, modified, display/work)."""
    return await _call("list_parts")


@mcp.tool(annotations=_rw("Export"), structured_output=False)
async def nx_export(
    path: Annotated[str, Field(description="Output file; the extension picks the format: .stp/.step, .x_t, .stl.")],
    bodies: Annotated[list[str] | None, Field(description="Bodies to export (x_t/stl); default all solids.")] = None,
    tolerance: Annotated[float | None, Field(description="STL chord tolerance (default 0.02).")] = None,
) -> Any:
    """Export the work part's solids to STEP AP214, Parasolid text or binary STL. STEP is
    translated from the saved file: save first."""
    return await _call("export", {"path": path, "bodies": bodies, "tolerance": tolerance})


# ============================================================================ parameters


@mcp.tool(annotations=_rw("Expressions"), structured_output=False)
async def nx_expressions(
    set: Annotated[
        dict[str, Any] | None,
        Field(description='Create or edit: {"L": 120, "T": "L/10", "n_ribs": {"value": 8, "unit": "none"}, '
              '"a": {"value": 2, "unit": "deg"}}. New names default to length units; names like n_*, *_count '
              'are unitless and *angle*/*draft* are degrees unless "unit" is given (mm|inch|deg|none).'),
    ] = None,
    delete: list[str] | None = None,
    all: Annotated[bool, Field(description="Also list NX's internal p### expressions.")] = False,
) -> Any:
    """Create/edit/delete expressions (the model updates) and list them. With no arguments it
    only lists. Dimensions in other tools can then be expression names/formulas."""
    return await _call("expressions", {"set": set, "delete": delete, "all": all})


# ============================================================================ sketch / features

SHAPES_DOC = (
    "2D shapes in plane coordinates (u, v): "
    '{"type":"line","start":[u,v],"end":[u,v]}; '
    '{"type":"polyline","points":[[u,v],...],"closed":true}; '
    '{"type":"rect","corner1":[u,v],"corner2":[u,v]} or {"type":"rect","center":[u,v],"width":w,"height":h,"angle":deg}; '
    '{"type":"circle","center":[u,v],"radius":r}; '
    '{"type":"arc","center":[u,v],"radius":r,"start_angle":deg,"end_angle":deg} or {"type":"arc","start":..,"mid":..,"end":..}; '
    '{"type":"polygon","center":[u,v],"sides":6,"across_flats":s|"radius":r,"angle":deg}; '
    '{"type":"slot","start":[u,v],"end":[u,v],"width":w}. '
    "Closed loops inside loops become holes. Optional \"name\" per shape labels its dimensions. "
    "The sketch is constrained and dimensioned automatically. Formulas (\"L\", \"L/2\") in rect "
    "width/height/center, circle diameter/radius/center, arc radius/center, polygon across_flats/"
    "diameter/center and slot width/start are bound to the driving dimensions and stay live; "
    "polyline points are evaluated once (edit the reported dimensions instead)."
)
REFS_DOC = (
    'Model edges projected into the sketch as references for constraints/dimensions: "face" '
    '(edges of the sketch face; the default when plane is a face), "none" (default otherwise) '
    'or an edge spec like {"parallel":"X"}.'
)
CONSTRAIN_DOC = "Constrain and dimension the sketch (default true). false = loose curves."
DIMS_DOC = ('Dimension style: "auto" (default) or "radial" (turned profile: every diameter step as a radius '
            'from the axis; chosen automatically when revolving about the sketch\'s v axis).')
PLANE_DOC = (
    'Sketch plane: "XY" | "XZ" | "YZ" | {"plane":"XY","offset":z} | '
    '{"origin":[x,y,z],"normal":[..],"u_axis":[..]} | {"face":{"normal":"+Z","which":"max"},"body":..}.'
)
BOOL_DOC = "none (new body) | unite | subtract | intersect."
TARGET_DOC = "Target body for the boolean (name, feature like 'EXTRUDE(3)' or '#tag'); default the only solid."


@mcp.tool(annotations=_rw("Sketch"), structured_output=False)
async def nx_sketch(
    shapes: Annotated[list[dict[str, Any]], Field(description=SHAPES_DOC)],
    plane: Annotated[str | dict[str, Any], Field(description=PLANE_DOC)] = "XY",
    name: str | None = None,
    references: Annotated[str | dict[str, Any] | list[Any] | None, Field(description=REFS_DOC)] = None,
    constrain: Annotated[bool, Field(description=CONSTRAIN_DOC)] = True,
    dimensions: Annotated[str | None, Field(description=DIMS_DOC)] = None,
) -> Any:
    """Create a fully constrained, dimensioned sketch with the given shapes. Usually you don't
    need this: nx_extrude and nx_revolve accept plane+shapes directly. Use it to reuse one
    profile for several features. Returns constraints.status, dof_left and every dimension."""
    return await _call("sketch", {"plane": plane, "shapes": shapes, "name": name, "references": references,
                                  "constrain": constrain, "dimensions": dimensions})


@mcp.tool(annotations=_rw("Extrude"), structured_output=False)
async def nx_extrude(
    distance: Annotated[Num | None, Field(description="Length (0 -> distance). With symmetric: total length.")] = None,
    shapes: Annotated[list[dict[str, Any]] | None, Field(description=SHAPES_DOC)] = None,
    plane: Annotated[str | dict[str, Any] | None, Field(description=PLANE_DOC)] = None,
    sketch: Annotated[str | None, Field(description="Existing sketch name instead of plane+shapes.")] = None,
    start: Annotated[Num | None, Field(description="Start offset along the direction (default 0).")] = None,
    end: Annotated[Num | None, Field(description="End offset (alternative to distance).")] = None,
    symmetric: bool = False,
    through_all: Annotated[bool, Field(description="Extend through everything (typical for cuts).")] = False,
    direction: Annotated[str | list[float] | None, Field(description='Default: plane normal. "X", "-Z" or [x,y,z].')] = None,
    reverse: bool = False,
    draft: Annotated[Num | None, Field(description="Draft angle in degrees from the profile; positive tapers inward along the direction.")] = None,
    boolean: Annotated[Literal["none", "unite", "subtract", "intersect"], Field(description=BOOL_DOC)] = "none",
    target: Annotated[str | list[str] | None, Field(description=TARGET_DOC)] = None,
    name: Annotated[str | None, Field(description="Feature name (also names its sketch '<name>_sketch').")] = None,
    references: Annotated[str | dict[str, Any] | list[Any] | None, Field(description=REFS_DOC)] = None,
    constrain: Annotated[bool, Field(description=CONSTRAIN_DOC)] = True,
) -> Any:
    """Extrude a profile (new sketch from plane+shapes, or an existing sketch). Returns the
    feature, the sketch's dimensions (profile.constraints) and every solid's bbox/volume."""
    return await _call("extrude", locals())


@mcp.tool(annotations=_rw("Revolve"), structured_output=False)
async def nx_revolve(
    shapes: Annotated[list[dict[str, Any]] | None, Field(description=SHAPES_DOC + " For turned parts draw the half-section on XZ: u = radius (>= 0), v = height.")] = None,
    plane: Annotated[str | dict[str, Any] | None, Field(description=PLANE_DOC)] = "XZ",
    sketch: str | None = None,
    axis: Annotated[str | dict[str, Any], Field(description='"Z" (through origin) or {"origin":[..],"direction":"Z"|[..]}.')] = "Z",
    angle: Annotated[Num | None, Field(description="End angle (default 360).")] = None,
    start_angle: Num | None = None,
    boolean: Annotated[Literal["none", "unite", "subtract", "intersect"], Field(description=BOOL_DOC)] = "none",
    target: Annotated[str | list[str] | None, Field(description=TARGET_DOC)] = None,
    name: str | None = None,
    references: Annotated[str | dict[str, Any] | list[Any] | None, Field(description=REFS_DOC)] = None,
    constrain: Annotated[bool, Field(description=CONSTRAIN_DOC)] = True,
    dimensions: Annotated[str | None, Field(description=DIMS_DOC)] = None,
) -> Any:
    """Revolve a profile about an axis (shafts, caps, bottles, grooves with boolean subtract).
    A half-section about the sketch's v axis is dimensioned as radii from the axis."""
    return await _call("revolve", locals())


@mcp.tool(annotations=_rw("Primitive"), structured_output=False)
async def nx_primitive(
    type: Literal["block", "cylinder", "sphere"],
    size: Annotated[list[Num] | None, Field(description="block: [x, y, z] lengths.")] = None,
    origin: Annotated[list[float] | None, Field(description="block: min corner; cylinder: base centre. Default [0,0,0].")] = None,
    center: Annotated[list[float] | None, Field(description="block: centre (numeric size); sphere: centre.")] = None,
    diameter: Num | None = None,
    radius: Num | None = None,
    height: Annotated[Num | None, Field(description="cylinder height along direction.")] = None,
    direction: Annotated[str | list[float] | None, Field(description='cylinder axis, default "Z".')] = None,
    boolean: Annotated[Literal["none", "unite", "subtract", "intersect"], Field(description=BOOL_DOC)] = "none",
    target: Annotated[str | list[str] | None, Field(description=TARGET_DOC)] = None,
    name: str | None = None,
) -> Any:
    """Block, cylinder or sphere feature, optionally combined with a target body.
    A hole = cylinder with boolean "subtract"."""
    return await _call("primitive", locals())


@mcp.tool(annotations=_rw("Boolean"), structured_output=False)
async def nx_boolean(
    operation: Literal["unite", "subtract", "intersect"],
    tools: Annotated[str | list[str], Field(description="Tool body/bodies (names, feature ids like 'EXTRUDE(4)', or '#tag').")],
    target: Annotated[str | None, Field(description="Target body; default the only other solid.")] = None,
    keep_tools: bool = False,
    keep_target: bool = False,
    name: str | None = None,
) -> Any:
    """Boolean between existing bodies."""
    return await _call("boolean", locals())


EDGE_SPEC_DOC = (
    "Edge spec (keys AND-ed) or a list of specs (union): "
    '"all"; {"kind":"linear|circular"}; {"parallel":"Z"} (linear edges); {"axis":"Z"} (circles about Z); '
    '{"radius":r or [min,max]}; {"center":[x,y,z]}; {"z":v} / {"x":[min,max]} (whole edge at/in range); '
    '{"length":l}; {"face":<face spec>} (edges of those faces); {"faces":[specA, specB]} (edges between them); '
    '{"near":[x,y,z],"count":n}; {"indices":[..]} from nx_describe_body; {"body": ...} picks the body. '
    'Face spec: {"normal":"+Z"} (planar, outward), {"kind":"cylindrical","radius":5}, {"axis":"Z"}, '
    '{"which":"max","along":"Z"} (extreme ones), {"z":[a,b]}, {"near":[..]}, {"indices":[..]}.'
)


@mcp.tool(annotations=_rw("Blend"), structured_output=False)
async def nx_blend(
    edges: Annotated[Spec | None, Field(description=EDGE_SPEC_DOC)] = None,
    radius: Num | None = None,
    sets: Annotated[list[dict[str, Any]] | None, Field(description='Several radii in one feature: [{"edges": spec, "radius": r}, ...].')] = None,
    body: Annotated[str | None, Field(description="Body for the specs (default the only solid).")] = None,
    name: str | None = None,
) -> Any:
    """Edge blend (fillet/round). Example: top outline R2 =
    edges={"face":{"normal":"+Z","which":"max"}}, radius=2; vertical edges: {"parallel":"Z"}."""
    return await _call("blend", locals())


@mcp.tool(annotations=_rw("Chamfer"), structured_output=False)
async def nx_chamfer(
    edges: Annotated[Spec, Field(description=EDGE_SPEC_DOC)],
    distance: Num,
    distance2: Annotated[Num | None, Field(description="Second offset (asymmetric chamfer).")] = None,
    angle: Annotated[Num | None, Field(description="Angle in degrees (offset + angle chamfer).")] = None,
    reverse: bool = False,
    body: str | None = None,
    name: str | None = None,
) -> Any:
    """Chamfer edges: symmetric (distance), two offsets, or offset + angle."""
    return await _call("chamfer", locals())


@mcp.tool(annotations=_rw("Shell"), structured_output=False)
async def nx_shell(
    thickness: Num,
    remove_faces: Annotated[Spec | None, Field(description='Faces to open, e.g. {"normal":"+Z","which":"max"}. None = closed hollow body.')] = None,
    body: str | None = None,
    outward: Annotated[bool, Field(description="Add thickness outside instead of inside.")] = False,
    name: str | None = None,
) -> Any:
    """Shell a solid to a uniform wall thickness (housings, cups, caps)."""
    return await _call("shell", locals())


@mcp.tool(annotations=_rw("Pattern"), structured_output=False)
async def nx_pattern(
    features: Annotated[str | list[str], Field(description="Features to copy (names or ids like 'EXTRUDE(5)').")],
    kind: Literal["circular", "linear"] = "circular",
    count: Annotated[Num | None, Field(description="Number of instances including the original.")] = None,
    axis: Annotated[str | dict[str, Any] | None, Field(description='circular: "Z" or {"origin":[..],"direction":..}.')] = "Z",
    angle: Annotated[Num | None, Field(description="circular pitch angle; default 360/count.")] = None,
    span: Annotated[Num | None, Field(description="circular: total span angle instead of pitch.")] = None,
    direction: Annotated[str | list[float] | None, Field(description="linear: first direction.")] = None,
    spacing: Annotated[Num | None, Field(description="linear: pitch along direction.")] = None,
    direction2: str | list[float] | None = None,
    count2: Num | None = None,
    spacing2: Num | None = None,
    name: str | None = None,
) -> Any:
    """Pattern features circularly or linearly (ribs, holes, teeth). Pattern the cutting/adding
    feature, not the whole body."""
    return await _call("pattern", locals())


@mcp.tool(annotations=_rw("Mirror"), structured_output=False)
async def nx_mirror(
    plane: Annotated[str | dict[str, Any], Field(description='Mirror plane: "YZ" (x=0), "XZ", "XY", {"plane":"YZ","offset":x} or origin/normal.')] = "YZ",
    features: Annotated[str | list[str] | None, Field(description="Mirror these features (they act on the same body).")] = None,
    bodies: Annotated[str | list[str] | None, Field(description="Or mirror whole bodies (creates new bodies; unite with nx_boolean).")] = None,
    name: str | None = None,
) -> Any:
    """Mirror features or bodies across a plane."""
    return await _call("mirror", locals())


@mcp.tool(annotations=_rw("Edit features", destructive=True), structured_output=False)
async def nx_features(
    action: Literal["delete", "suppress", "unsuppress", "rename"],
    features: Annotated[str | list[str], Field(description="Feature names / ids from nx_model_info.")],
    name: Annotated[str | None, Field(description="New name for rename.")] = None,
) -> Any:
    """Delete, suppress, unsuppress or rename features. To change a dimension, edit its
    expression with nx_expressions instead of rebuilding."""
    return await _call("features", locals())


# ============================================================================ inspect


@mcp.tool(annotations=_ro("Model info"), structured_output=False)
async def nx_model_info(
    features: bool = True,
    mass: Annotated[bool, Field(description="Include each solid's volume.")] = True,
) -> Any:
    """Feature tree (names, ids, types, suppressed), solids with bbox/volume, sketches and
    user expressions of the work part."""
    return await _call("model_info", {"features": features, "mass": mass})


@mcp.tool(annotations=_ro("Describe body"), structured_output=False)
async def nx_describe_body(
    body: str | None = None,
    faces: Annotated[Spec | bool | None, Field(description="Face spec to filter, true for all, false for none.")] = None,
    edges: Annotated[Spec | bool | None, Field(description="Edge spec to filter, true for all, false for none. " + EDGE_SPEC_DOC)] = None,
    limit: int = 150,
) -> Any:
    """Faces (kind, normal/axis, radius, box) and edges (kind, ends, centre, radius, length)
    of a body. Use it to design and test edge/face specs before blending or cutting."""
    return await _call("describe_body", locals())


@mcp.tool(annotations=_ro("Measure"), structured_output=False)
async def nx_measure(
    bodies: Annotated[str | list[str] | None, Field(description="Default: all solids.")] = None,
    density: Annotated[float | None, Field(description="g/cm3 for mass (PP 0.905, ABS 1.05, steel 7.85, Al 2.70).")] = None,
) -> Any:
    """Volume, surface area, centroid, bounding box and optional mass."""
    return await _call("measure", locals())


@mcp.tool(annotations=_rw("Mold check"), structured_output=False)
async def nx_mold_check(
    pull: Annotated[str | list[float], Field(description='Mold opening (pull) direction: "+Z", "-Y" or [x,y,z]. The cavity moves this way.')] = "+Z",
    min_draft: Annotated[float, Field(description="Minimum draft angle in degrees (typ. 0.5-1 textured 3+).")] = 1.0,
    body: Annotated[str | None, Field(description="Body (name, feature, '#tag'); default the only solid.")] = None,
    undercuts: Annotated[bool, Field(description="Check undercuts (ray from each face along its demold direction).")] = True,
    thickness: Annotated[bool, Field(description="Measure wall thickness.")] = True,
    min_wall: Annotated[float | None, Field(description="Flag walls thinner than this.")] = None,
    max_wall: Annotated[float | None, Field(description="Flag walls thicker than this (sink marks).")] = None,
    show: Annotated[bool, Field(description="Show NX's Draft Analysis colours in the view (object MCP_DRAFT).")] = True,
    limit: Annotated[int, Field(description="Max problem faces listed.")] = 25,
) -> Any:
    """Injection-moulding check of a solid in well under a second: draft angle of every face
    against the pull direction (cavity/core side), faces too steep (< min_draft), faces that
    cross the parting (both sides), undercuts that need side actions/lifters, and wall
    thickness (min/nominal/max, thin and thick spots). Each problem names the face with its
    position and kind. Use this for any draft/moldability question."""
    return await _call("mold_check", locals())


@mcp.tool(annotations=_ro("Screenshot"), structured_output=False)
async def nx_screenshot(
    views: Annotated[
        list[str | dict[str, Any]] | None,
        Field(description='Views: iso, trimetric, top, bottom, front, back, left, right, or {"dir":[x,y,z],"up":[..]} (dir points to the viewer). Default ["iso"].'),
    ] = None,
    style: Annotated[Literal["shaded_edges", "shaded", "wireframe", "hidden", "studio"] | None, Field(description="Rendering style.")] = None,
    fit: bool = True,
) -> Any:
    """Images of the NX graphics window. The view stays at the last orientation."""
    result = await _call("screenshot", {"views": views, "style": style, "fit": fit})
    out: list[Any] = []
    for img in result.get("images", []):
        out.append(f"{img['view']}: {img['path']}")
        out.append(Image(path=img["path"]))
    return out


@mcp.tool(annotations=_rw("View"), structured_output=False)
async def nx_view(
    orient: Annotated[str | dict[str, Any] | None, Field(description='iso, top, front, ... or {"dir":[..],"up":[..]}')] = None,
    style: Literal["shaded_edges", "shaded", "wireframe", "hidden", "studio"] | None = None,
    fit: bool = True,
) -> Any:
    """Orient/fit the NX view for the user and set the rendering style."""
    return await _call("view", locals())


@mcp.tool(annotations=_rw("Display"), structured_output=False)
async def nx_display(
    bodies: str | list[str] | None = None,
    features: Annotated[str | list[str] | None, Field(description="Their bodies/curves.")] = None,
    sketches: Annotated[str | list[str] | None, Field(description='"all" or sketch names.')] = None,
    datums: bool = False,
    color: Annotated[str | list[float] | int | None, Field(description='"red", "#c08040", [r,g,b] 0-1, or an NX color index.')] = None,
    translucency: Annotated[int | None, Field(description="0-100.")] = None,
    hide: bool = False,
    show: bool = False,
) -> Any:
    """Color, translucency, hide or show objects (e.g. hide all sketches and datums when done)."""
    return await _call("display", locals())


# ============================================================================ undo / escape hatch


@mcp.tool(annotations=_rw("Undo", destructive=True), structured_output=False)
async def nx_undo(steps: Annotated[int, Field(ge=1)] = 1) -> Any:
    """Undo the last N MCP steps (each tool call is one step). Object ids may go stale.
    Steps before the last save/open/close cannot be undone (NX drops its history)."""
    return await _call("undo", {"steps": steps})


@mcp.tool(annotations=_rw("Execute C#"), structured_output=False)
async def nx_execute(
    code: Annotated[
        str,
        Field(description="C# 5 statements (no $\"\", ?., =>-members). In scope: session, uf (UFSession), wp (work Part), "
              "ctx (ctx.Warn, ctx.Mark), vars (dict kept between calls), helpers H.* (H.Body, H.Edges, H.Faces, "
              "H.Plane, H.Solids, H.BBox, H.Describe, H.SelectEdges/SelectFaces, H.Result, H.D(...)) and P.*. "
              "End with `return <value>;` (dicts/lists/NX objects are serialised)."),
    ],
    undo: Annotated[bool, Field(description="Wrap in an undo mark (rolled back on exception).")] = True,
    usings: Annotated[list[str] | None, Field(description="Extra namespaces, e.g. ['NXOpen.Assemblies'].")] = None,
) -> Any:
    """Run a C# NXOpen snippet inside NX for anything the other tools do not cover (sweeps,
    threads, helices, draft faces, assemblies, drawings, attributes...). Check member names
    with nx_api_docs first. Builder pattern: b = wp.Features.CreateXxxBuilder(null); set props;
    Feature f = b.CommitFeature(); b.Destroy() in finally."""
    return await _call("exec", {"code": code, "undo": undo, "usings": usings})


@mcp.tool(annotations=_rw("Reload ops"), structured_output=False)
async def nx_reload() -> Any:
    """Recompile the host's operation library (ops\\*.cs in the repo) after editing it,
    without restarting NX. Compile errors come back with file(line)."""
    return await _call("reload", {}, 120)


@mcp.tool(annotations=_ro("NXOpen API docs"), structured_output=False)
async def nx_api_docs(
    query: Annotated[str | None, Field(description="Search terms matched against member full names, e.g. 'SweptBuilder Guide' or 'UFModl AskFaceData'.")] = None,
    type_name: Annotated[str | None, Field(description="List members of a type, e.g. 'NXOpen.Features.HelixBuilder' or 'HelixBuilder'.")] = None,
    filter: Annotated[str | None, Field(description="Filter for type_name members.")] = None,
    limit: int = 60,
) -> Any:
    """Search the installed NXOpen .NET documentation (offline, exact names and signatures for
    this NX build). Works without NX running."""
    if type_name:
        rows = await asyncio.to_thread(apidocs.members_of, type_name, filter or "", limit)
    elif query:
        rows = await asyncio.to_thread(apidocs.search, query, limit)
    else:
        raise ToolError("Give query or type_name.")
    lines = [f"[{r['kind']}] {r['name']}" + (f" -- {r['doc'][:300]}" if r["doc"] else "") for r in rows]
    return "\n".join(lines) or "no matches"


def main() -> None:
    mcp.run()


if __name__ == "__main__":
    main()
