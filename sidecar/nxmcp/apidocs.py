"""Offline search in the NXOpen .NET XML documentation that ships with NX.

The docs (NXOpen.xml, NXOpen.UF.xml, ...) sit next to the managed assemblies in
NXBIN/managed. They hold one <member name="T:|M:|P:|F:|E:..."> per type/member with a
<summary>. Searching them needs no running NX, so the agent can check real member names
and signatures before writing NXOpen code.
"""

from __future__ import annotations

import os
import re
import sys
import xml.etree.ElementTree as ET
from functools import lru_cache
from pathlib import Path

DOC_FILES = ("NXOpen.xml", "NXOpen.UF.xml", "NXOpenUI.xml", "NXOpen.Utilities.xml")


def managed_dir() -> Path:
    root = os.environ.get("UGII_BASE_DIR") or r"C:\Program Files\Siemens\NX2506"
    return Path(root) / "NXBIN" / "managed"


def _text(el: ET.Element | None) -> str:
    if el is None:
        return ""
    parts = []
    for node in el.iter():
        if node.tag in ("see", "seealso") and node.get("cref"):
            parts.append(node.get("cref", "").split(":", 1)[-1])
        if node.text:
            parts.append(node.text)
        if node is not el and node.tail:
            parts.append(node.tail)
    return re.sub(r"\s+", " ", " ".join(parts)).strip()


@lru_cache(maxsize=1)
def _members() -> list[tuple[str, str, str]]:
    """(kind, full name, summary) for every documented member."""
    out: list[tuple[str, str, str]] = []
    base = managed_dir()
    for name in DOC_FILES:
        path = base / name
        if not path.exists():
            continue
        for _, el in ET.iterparse(path, events=("end",)):
            if el.tag != "member":
                continue
            full = el.get("name", "")
            if ":" in full:
                kind, ident = full.split(":", 1)
                summary = _text(el.find("summary"))
                params = [
                    f"{p.get('name')}: {_text(p)}" for p in el.findall("param") if p.get("name")
                ]
                ret = _text(el.find("returns"))
                extra = ""
                if params:
                    extra += " | params: " + "; ".join(params)
                if ret:
                    extra += " | returns: " + ret
                out.append((kind, ident, (summary + extra)[:600]))
            el.clear()
    return out


KIND = {"T": "type", "M": "method", "P": "property", "F": "field", "E": "event"}


def search(query: str, limit: int = 40, kinds: str = "") -> list[dict]:
    """Members whose full name contains every space-separated term of `query`
    (case-insensitive). A term may be a regex if it contains regex characters."""
    terms = [t for t in query.split() if t]
    pats = [re.compile(t if re.search(r"[\\^$*+?()\[\]|{}]", t) else re.escape(t), re.I) for t in terms]
    hits = []
    for kind, ident, summary in _members():
        if kinds and kind not in kinds:
            continue
        if all(p.search(ident) for p in pats):
            hits.append({"kind": KIND.get(kind, kind), "name": ident, "doc": summary})
    # exact type / shorter names first
    hits.sort(key=lambda h: (len(h["name"]), h["name"]))
    return hits[:limit]


def members_of(type_name: str, filter_: str = "", limit: int = 200) -> list[dict]:
    """All documented members of one type (e.g. NXOpen.Features.ExtrudeBuilder)."""
    if "." not in type_name:
        candidates = [i for k, i, _ in _members() if k == "T" and i.split(".")[-1] == type_name]
        if candidates:
            type_name = sorted(candidates, key=len)[0]
    prefix = type_name + "."
    f = re.compile(re.escape(filter_), re.I) if filter_ else None
    out = []
    for kind, ident, summary in _members():
        if kind == "T" and ident == type_name:
            out.insert(0, {"kind": "type", "name": ident, "doc": summary})
            continue
        if ident.startswith(prefix) and "." not in ident[len(prefix):].split("(")[0]:
            if f and not f.search(ident):
                continue
            out.append({"kind": KIND.get(kind, kind), "name": ident[len(prefix):], "doc": summary})
    return out[:limit]


if __name__ == "__main__":
    # CLI: apidocs.py members NXOpen.Features.ExtrudeBuilder [filter]
    #      apidocs.py search term term ...
    mode, *rest = sys.argv[1:]
    if mode == "members":
        rows = members_of(rest[0], rest[1] if len(rest) > 1 else "")
    else:
        rows = search(" ".join(rest), limit=60)
    for r in rows:
        doc = r["doc"]
        print(f"[{r['kind'][0]}] {r['name']}" + (f"  -- {doc[:220]}" if doc else ""))
