#!/usr/bin/env python3
"""
Incremental CodebaseMap generator for Oxyd14.

Scans Content.Shared, Content.Server, and Content.Client for EntitySystems and
emits compact, token-efficient API/internal/event/dependency summaries into:
    CodebaseMap/<SystemName>.txt
    CodebaseMap/_INDEX.txt

Subsequent runs only re-parse .cs files whose mtime_ns or size changed and only
rewrite output files whose generated content actually changed.

Usage:
    python Tools/generate_codebase_map.py
    python Tools/generate_codebase_map.py --force
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import sys
import time
from collections import defaultdict
from pathlib import Path
from typing import Any

SCHEMA_VERSION = 3

REPO_ROOT = Path(__file__).resolve().parent.parent
OUTPUT_DIR = REPO_ROOT / "CodebaseMap"
CACHE_PATH = OUTPUT_DIR / ".cache.json"

SOURCE_ROOTS = (
    ("Shared", REPO_ROOT / "Content.Shared"),
    ("Server", REPO_ROOT / "Content.Server"),
    ("Client", REPO_ROOT / "Content.Client"),
)

IGNORED_DIRS = {"bin", "obj", ".git", ".vs", ".idea"}

LIFECYCLE_METHODS = {
    "Initialize",
    "Shutdown",
    "Update",
    "FrameUpdate",
    "PostInject",
}

INVALID_RET_TOKENS = {
    "public",
    "protected",
    "private",
    "internal",
    "override",
    "virtual",
    "abstract",
    "sealed",
    "static",
    "async",
    "new",
    "return",
    "throw",
    "await",
    "yield",
    "if",
    "else",
    "for",
    "foreach",
    "while",
    "switch",
    "case",
    "lock",
    "using",
    "catch",
    "fixed",
    "when",
    "where",
    "get",
    "set",
    "init",
}

SUB_HANDLER_KEYWORDS = {"static", "async", "delegate", "new", "null", "default"}

# Patterns
RE_NAMESPACE = re.compile(r"^\s*namespace\s+([\w.]+)", re.MULTILINE)

RE_CLASS_DECL = re.compile(
    r"(?P<mods>(?:(?:public|internal|protected|private|sealed|abstract|static|partial|new)\s+)*)"
    r"class\s+(?P<name>[A-Za-z_]\w*)"
    r"(?P<generics><[^>{};]+>)?"
    r"(?:\s*\([^)]*\))?"  # optional primary constructor
    r"(?:\s*:\s*(?P<bases>[^{;]+?))?"
    r"\s*(?:where\s+[^{]+)?\{",
    re.MULTILINE,
)

RE_DEPENDENCY_FIELD = re.compile(
    r"\[Dependency(?:\([^\]]*\))?\]\s*"
    r"(?:(?:private|protected|public|internal|readonly)\s+)*"
    r"(?P<type>[A-Za-z_][\w.<>,\s?]+?)\s+"
    r"(?P<name>[A-Za-z_]\w*)\s*(?:=|;)",
    re.MULTILINE,
)

RE_ENTITY_QUERY = re.compile(r"EntityQuery<\s*([\w.]+)\s*>")

# Manual subscriptions: SubscribeLocalEvent<Comp, Ev>(OnHandler, ...) or SubscribeLocalEvent<Ev>(OnHandler)
RE_MANUAL_SUB = re.compile(
    r"\bSubscribe(?:Local|Network|All)Event\s*<\s*([^>]+?)\s*>\s*\(\s*(?:this\.)?(?P<handler>[A-Za-z_]\w*)?\s*(?=[,)])"
)

# Attribute subscriptions: [SubscribeLocalEvent] / [SubscribeNetworkEvent]
RE_ATTR_SUB = re.compile(
    r"\[Subscribe(?:Local|Network)Event(?:\([^\]]*\))?\]"
)

# Raised events
RE_RAISE_GENERIC = re.compile(
    r"\bRaise(?:Local|Network|Predictive)Event\s*<\s*([A-Za-z_][\w.]*)\s*>"
)
RE_RAISE_NEW = re.compile(
    r"\bRaise(?:Local|Network|Predictive)Event\s*\([^;]*?\bnew\s+([A-Za-z_][\w.]*)\s*[({]"
)
RE_VAR_EVENT_NEW = re.compile(
    r"\b(?:var|[A-Za-z_][\w.<>?]*)\s+([a-zA-Z_]\w*)\s*=\s*new\s+([A-Za-z_][\w.]*Event\w*)\s*[({]"
)
RE_RAISE_VAR = re.compile(
    r"\bRaise(?:Local|Network|Predictive)Event\s*\((?:[^,)]*,\s*)?(?:ref\s+)?([a-zA-Z_]\w*)\b"
)

# Method declarations at class member depth (any visibility, including implicit private)
RE_METHOD_HEADER = re.compile(
    r"^(?:(?P<mods>(?:(?:public|protected|internal|private|override|virtual|abstract|sealed|static|async|new|unsafe|extern|partial)\s+)+))?"
    r"(?P<ret>(?:[A-Za-z_][\w.<>,\[\]\s?()*]*?|\([^)]+\)))\s+"
    r"(?P<name>[A-Za-z_]\w*(?:<[^>]+>)?)\s*"
    r"\((?P<params>.*)\)\s*(?:where\s+.+)?$",
    re.DOTALL,
)

# Event handler parameter types for [SubscribeLocalEvent] / [SubscribeNetworkEvent]
RE_PARAM_TYPE = re.compile(
    r"^(?:(?:ref|in|out|params|scoped)\s+)*([A-Za-z_][\w.<>,\s?]*?)\s+[A-Za-z_@]\w*(?:\s*=.*)?$"
)


def strip_comments_and_strings_preserve_lines(src: str) -> str:
    """
    Replace comments and string/char literals with spaces (preserving newlines)
    so brace depth and structural regexes never false-match inside them.
    """
    out: list[str] = []
    i = 0
    n = len(src)
    while i < n:
        ch = src[i]
        nxt = src[i + 1] if i + 1 < n else ""

        # Line comment
        if ch == "/" and nxt == "/":
            while i < n and src[i] != "\n":
                out.append(" ")
                i += 1
            continue

        # Block comment
        if ch == "/" and nxt == "*":
            out.append("  ")
            i += 2
            while i < n:
                if src[i] == "*" and i + 1 < n and src[i + 1] == "/":
                    out.append("  ")
                    i += 2
                    break
                out.append("\n" if src[i] == "\n" else " ")
                i += 1
            continue

        # Raw string literal """ ... """
        if ch == '"' and src[i : i + 3] == '"""':
            qcount = 0
            while i + qcount < n and src[i + qcount] == '"':
                qcount += 1
            out.append(" " * qcount)
            i += qcount
            end_seq = '"' * qcount
            while i < n:
                if src.startswith(end_seq, i):
                    out.append(" " * qcount)
                    i += qcount
                    break
                out.append("\n" if src[i] == "\n" else " ")
                i += 1
            continue

        # Verbatim string @"..." or $@"..." or @$"..."
        if (
            (ch == "@" and nxt == '"')
            or (ch == "$" and nxt == "@" and i + 2 < n and src[i + 2] == '"')
            or (ch == "@" and nxt == "$" and i + 2 < n and src[i + 2] == '"')
        ):
            start_len = 2 if ch == "@" and nxt == '"' else 3
            out.append(" " * start_len)
            i += start_len
            while i < n:
                if src[i] == '"':
                    if i + 1 < n and src[i + 1] == '"':
                        out.append("  ")
                        i += 2
                        continue
                    out.append(" ")
                    i += 1
                    break
                out.append("\n" if src[i] == "\n" else " ")
                i += 1
            continue

        # Regular or interpolated string
        if ch == '"' or (ch == "$" and nxt == '"'):
            if ch == "$":
                out.append("  ")
                i += 2
            else:
                out.append(" ")
                i += 1
            while i < n:
                if src[i] == "\\":
                    out.append("  ")
                    i += 2
                    continue
                if src[i] == '"':
                    out.append(" ")
                    i += 1
                    break
                out.append("\n" if src[i] == "\n" else " ")
                i += 1
            continue

        # Char literal
        if ch == "'":
            out.append(" ")
            i += 1
            while i < n:
                if src[i] == "\\":
                    out.append("  ")
                    i += 2
                    continue
                if src[i] == "'":
                    out.append(" ")
                    i += 1
                    break
                out.append("\n" if src[i] == "\n" else " ")
                i += 1
            continue

        out.append(ch)
        i += 1

    return "".join(out)


def find_matching_brace(text: str, open_idx: int) -> int:
    depth = 0
    n = len(text)
    for i in range(open_idx, n):
        c = text[i]
        if c == "{":
            depth += 1
        elif c == "}":
            depth -= 1
            if depth == 0:
                return i
    return n - 1


def split_top_level(text: str, sep: str = ",") -> list[str]:
    parts: list[str] = []
    buf: list[str] = []
    angle = paren = bracket = brace = 0
    for ch in text:
        if ch == "<":
            angle += 1
        elif ch == ">":
            angle = max(0, angle - 1)
        elif ch == "(":
            paren += 1
        elif ch == ")":
            paren = max(0, paren - 1)
        elif ch == "[":
            bracket += 1
        elif ch == "]":
            bracket = max(0, bracket - 1)
        elif ch == "{":
            brace += 1
        elif ch == "}":
            brace = max(0, brace - 1)
        elif ch == sep and angle == 0 and paren == 0 and bracket == 0 and brace == 0:
            parts.append("".join(buf).strip())
            buf = []
            continue
        buf.append(ch)
    tail = "".join(buf).strip()
    if tail:
        parts.append(tail)
    return parts


def simplify_type(t: str) -> str:
    t = re.sub(r"\s+", " ", t).strip()
    t = re.sub(r"\b(?:[A-Za-z_]\w*\.)+([A-Za-z_]\w*)", r"\1", t)
    return t


def extract_xml_summary(raw_lines: list[str], line_idx: int) -> str:
    """Extract a concise single-line summary from XML doc comments above line_idx."""
    doc_lines: list[str] = []
    i = line_idx - 1
    while i >= 0:
        stripped = raw_lines[i].strip()
        if stripped.startswith("///"):
            doc_lines.append(stripped[3:].strip())
            i -= 1
        elif stripped.startswith("[") or stripped == "":
            if doc_lines:
                break
            i -= 1
        else:
            break
    if not doc_lines:
        return ""
    doc_lines.reverse()
    joined = " ".join(doc_lines)
    m = re.search(r"<summary>(.*?)</summary>", joined, re.DOTALL | re.IGNORECASE)
    summary = m.group(1) if m else joined
    summary = re.sub(r'<see\s+cref="([^"]+)"\s*/>', lambda mm: mm.group(1).split(".")[-1], summary)
    summary = re.sub(r'<paramref\s+name="([^"]+)"\s*/>', r"\1", summary)
    summary = re.sub(r"<[^>]+>", "", summary)
    summary = re.sub(r"\s+", " ", summary).strip()
    if len(summary) > 90:
        summary = summary[:87].rstrip() + "..."
    return summary


def extract_class_members(
    class_name: str,
    raw_src: str,
    clean_src: str,
    body_start: int,
    body_end: int,
) -> tuple[list[dict[str, str]], list[str], list[str]]:
    """
    Scan class body at depth 0 to extract:
      - public_methods: list of {"sig": ..., "doc": ...}
      - internal_methods: list of compact signature strings (private/internal/protected/lifecycle)
      - attr_events: list of "[Comp] Event->Handler" or "Event->Handler"
    """
    raw_lines = raw_src.splitlines()
    line_offsets: list[int] = [0]
    for ln in raw_src.splitlines(keepends=True):
        line_offsets.append(line_offsets[-1] + len(ln))

    def offset_to_line(pos: int) -> int:
        lo, hi = 0, len(line_offsets) - 1
        while lo < hi:
            mid = (lo + hi + 1) // 2
            if line_offsets[mid] <= pos:
                lo = mid
            else:
                hi = mid - 1
        return lo

    public_methods: list[dict[str, str]] = []
    internal_methods: list[str] = []
    attr_events: list[str] = []

    depth = 0
    i = body_start + 1
    stmt_start = i

    while i < body_end:
        ch = clean_src[i]
        if ch == "{":
            if depth == 0:
                header_clean = clean_src[stmt_start:i]
                header_raw = raw_src[stmt_start:i]
                _process_member_header(
                    class_name,
                    header_clean,
                    header_raw,
                    stmt_start,
                    raw_lines,
                    offset_to_line,
                    public_methods,
                    internal_methods,
                    attr_events,
                )
            depth += 1
        elif ch == "}":
            depth = max(0, depth - 1)
            if depth == 0:
                stmt_start = i + 1
        elif ch == ";" and depth == 0:
            stmt_clean = clean_src[stmt_start:i]
            if "=>" in stmt_clean and "(" in stmt_clean:
                arrow_pos = stmt_clean.find("=>")
                header_clean = stmt_clean[:arrow_pos]
                header_raw = raw_src[stmt_start : stmt_start + arrow_pos]
                _process_member_header(
                    class_name,
                    header_clean,
                    header_raw,
                    stmt_start,
                    raw_lines,
                    offset_to_line,
                    public_methods,
                    internal_methods,
                    attr_events,
                )
            stmt_start = i + 1
        i += 1

    return public_methods, internal_methods, attr_events


def _process_member_header(
    class_name: str,
    header_clean: str,
    header_raw: str,
    stmt_start: int,
    raw_lines: list[str],
    offset_to_line: Any,
    public_methods: list[dict[str, str]],
    internal_methods: list[str],
    attr_events: list[str],
) -> None:
    stripped = header_clean.strip()
    if not stripped or "(" not in stripped:
        return

    has_sub_attr = bool(RE_ATTR_SUB.search(stripped))

    # Strip leading attributes [...] to isolate the method signature
    sig_clean = stripped
    while sig_clean.startswith("["):
        depth = 0
        end_idx = -1
        for idx, c in enumerate(sig_clean):
            if c == "[":
                depth += 1
            elif c == "]":
                depth -= 1
                if depth == 0:
                    end_idx = idx
                    break
        if end_idx == -1:
            break
        sig_clean = sig_clean[end_idx + 1 :].lstrip()

    # Skip nested types, delegates, operators, indexers, field initializers
    if re.search(r"\b(class|struct|record|interface|enum|delegate|operator|event)\b", sig_clean):
        return
    if "=" in sig_clean.split("(", 1)[0]:
        return

    sig_one_line = re.sub(r"\s+", " ", sig_clean).strip()
    m = RE_METHOD_HEADER.match(sig_one_line)
    if not m:
        return

    mods_list = (m.group("mods") or "").split()
    ret = simplify_type(m.group("ret"))
    name = m.group("name").strip()
    base_name = name.split("<")[0]

    # Reject invalid return types, constructors, and control-flow keywords
    if not ret or ret in INVALID_RET_TOKENS or base_name == class_name:
        return
    if any(tok in INVALID_RET_TOKENS for tok in ret.split()):
        return

    # Record attribute-based event subscription WITH method name
    if has_sub_attr:
        params = split_top_level(m.group("params"), ",")
        param_types: list[str] = []
        for p in params:
            p_no_attr = re.sub(r"\[[^\]]*\]\s*", "", p).strip()
            tm = RE_PARAM_TYPE.match(p_no_attr)
            if tm:
                param_types.append(simplify_type(tm.group(1)))
        ev_label = _format_attr_event(param_types, base_name)
        if ev_label:
            attr_events.append(ev_label)

    # Reconstruct clean parameter list from raw header (preserves string default values)
    raw_no_comments = re.sub(r"//[^\n]*", "", header_raw)
    raw_no_comments = re.sub(r"/\*.*?\*/", "", raw_no_comments, flags=re.DOTALL)
    pm_raw = re.search(re.escape(name) + r"\s*\(", raw_no_comments)
    if pm_raw:
        lparen = pm_raw.end() - 1
        rparen = raw_no_comments.rfind(")")
        if rparen > lparen:
            params_raw = re.sub(r"\s+", " ", raw_no_comments[lparen + 1 : rparen]).strip()
        else:
            params_raw = re.sub(r"\s+", " ", m.group("params")).strip()
    else:
        params_raw = re.sub(r"\s+", " ", m.group("params")).strip()

    is_public = "public" in mods_list
    is_protected_api = "protected" in mods_list and ("virtual" in mods_list or "abstract" in mods_list)

    if (is_public or is_protected_api) and base_name not in LIFECYCLE_METHODS:
        first_non_ws = len(header_clean) - len(header_clean.lstrip())
        decl_line = offset_to_line(stmt_start + first_non_ws)
        summary = extract_xml_summary(raw_lines, decl_line)
        prefix = "[protected] " if not is_public else ""
        public_methods.append({"sig": f"{prefix}{ret} {name}({params_raw})", "doc": summary})
    else:
        # Internal / private / non-virtual protected / lifecycle method
        vis = ""
        if "internal" in mods_list:
            vis = "[internal] "
        elif "protected" in mods_list:
            vis = "[protected] "
        internal_methods.append(f"{vis}{ret} {name}({params_raw})")


def _format_attr_event(param_types: list[str], handler_name: str) -> str:
    if not param_types:
        return ""
    first = param_types[0]
    m_ent = re.match(r"Entity<\s*([^>]+)\s*>", first)
    if m_ent and len(param_types) >= 2:
        return f"[{m_ent.group(1).strip()}] {param_types[1]}->{handler_name}"
    if first == "EntityUid" and len(param_types) >= 3:
        return f"[{param_types[1]}] {param_types[2]}->{handler_name}"
    return f"{param_types[0]}->{handler_name}"


def parse_cs_file(side: str, abs_path: Path, rel_path: str) -> list[dict[str, Any]]:
    try:
        raw_src = abs_path.read_text(encoding="utf-8-sig", errors="replace")
    except OSError:
        return []

    clean_src = strip_comments_and_strings_preserve_lines(raw_src)
    ns_match = RE_NAMESPACE.search(clean_src)
    namespace = ns_match.group(1) if ns_match else ""

    classes: list[dict[str, Any]] = []

    for m in RE_CLASS_DECL.finditer(clean_src):
        prefix = clean_src[: m.start()]
        brace_depth = prefix.count("{") - prefix.count("}")
        if brace_depth > 1:
            continue

        name = m.group("name")
        mods = m.group("mods") or ""
        bases_raw = m.group("bases") or ""
        bases: list[str] = []
        if bases_raw:
            for b in split_top_level(bases_raw, ","):
                b_clean = simplify_type(b)
                b_base = b_clean.split("<")[0].strip()
                if b_base:
                    bases.append(b_base)

        open_brace = m.end() - 1
        close_brace = find_matching_brace(clean_src, open_brace)
        body_clean = clean_src[open_brace : close_brace + 1]

        # Dependencies (type + declared variable name)
        dep_systems: list[tuple[str, str]] = []
        dep_queries: list[tuple[str, str]] = []
        for dm in RE_DEPENDENCY_FIELD.finditer(body_clean):
            dtype = simplify_type(dm.group("type"))
            dvar = dm.group("name").strip()
            qm = RE_ENTITY_QUERY.search(dtype)
            if qm:
                dep_queries.append((simplify_type(qm.group(1)), dvar))
            else:
                dep_systems.append((dtype, dvar))

        # Manual subscriptions with handler method name
        sub_events: list[str] = []
        for sm in RE_MANUAL_SUB.finditer(body_clean):
            targs = [simplify_type(x) for x in split_top_level(sm.group(1), ",")]
            handler = sm.group("handler") or ""
            if handler in SUB_HANDLER_KEYWORDS:
                handler = ""
            suffix = f"->{handler}" if handler else ""
            if len(targs) == 2:
                sub_events.append(f"[{targs[0]}] {targs[1]}{suffix}")
            elif len(targs) == 1:
                sub_events.append(f"{targs[0]}{suffix}")

        # Raised events
        raised_events: list[str] = []
        for rm in RE_RAISE_GENERIC.finditer(body_clean):
            raised_events.append(simplify_type(rm.group(1)))
        for rm in RE_RAISE_NEW.finditer(body_clean):
            raised_events.append(simplify_type(rm.group(1)))

        var_events: dict[str, str] = {}
        for vm in RE_VAR_EVENT_NEW.finditer(body_clean):
            var_events[vm.group(1)] = simplify_type(vm.group(2))
        if var_events:
            for rv in RE_RAISE_VAR.finditer(body_clean):
                vname = rv.group(1)
                if vname in var_events:
                    raised_events.append(var_events[vname])

        # Methods (public + internals) & attribute-subscribed events
        public_methods, internal_methods, attr_events = extract_class_members(
            name, raw_src, clean_src, open_brace, close_brace
        )
        sub_events.extend(attr_events)

        classes.append(
            {
                "side": side,
                "file": rel_path,
                "namespace": namespace,
                "name": name,
                "is_partial": "partial" in mods.split(),
                "is_abstract": "abstract" in mods.split(),
                "bases": bases,
                "dep_systems": sorted(set(dep_systems)),
                "dep_queries": sorted(set(dep_queries)),
                "sub_events": sorted(set(sub_events)),
                "raised_events": sorted(set(raised_events)),
                "public_methods": public_methods,
                "internal_methods": internal_methods,
            }
        )

    return classes


def is_known_system_base(base_name: str) -> bool:
    if base_name in {
        "EntitySystem",
        "PredictedEntitySystem",
        "VisualizerSystem",
        "GameRuleSystem",
    }:
        return True
    if base_name.endswith("System"):
        return True
    return False


def canonical_system_name(class_name: str) -> str:
    if (
        class_name.startswith("Shared")
        and len(class_name) > len("SharedSystem")
        and class_name[6].isupper()
        and class_name.endswith("System")
    ):
        return class_name[6:]
    return class_name


def extract_domain(rel_path: str) -> str:
    parts = rel_path.split("/")
    if len(parts) < 3:
        return "Root"
    sub = parts[1:-1]
    if not sub:
        return "Root"
    if sub[0].startswith("_") and len(sub) >= 2:
        return f"{sub[0]}/{sub[1]}"
    return sub[0]


def format_files_compact(files_by_side: dict[str, list[str]]) -> list[str]:
    """
    Format files compactly per side without repeating [Shared]/[Server]/[Client].
    Partials sharing the same directory and stem collapse into:
        Dir/Stem.{cs, PartA.cs, PartB.cs}
    """
    out: list[str] = []
    for side in ("Shared", "Server", "Client"):
        flist = files_by_side.get(side)
        if not flist:
            continue
        # Group by (dir, stem_before_first_dot)
        groups: dict[tuple[str, str], list[str]] = defaultdict(list)
        for fpath in sorted(set(flist)):
            parent, fname = fpath.rsplit("/", 1) if "/" in fpath else ("", fpath)
            stem, rest = fname.split(".", 1) if "." in fname else (fname, "")
            groups[(parent, stem)].append(rest)

        compact_items: list[str] = []
        for (parent, stem), suffixes in sorted(groups.items()):
            prefix = f"{parent}/{stem}" if parent else stem
            if len(suffixes) == 1:
                compact_items.append(f"{prefix}.{suffixes[0]}" if suffixes[0] else prefix)
            else:
                # Put plain "cs" first, then sorted partials
                suffixes_sorted = sorted(suffixes, key=lambda s: (0 if s == "cs" else 1, s))
                compact_items.append(f"{prefix}.{{{', '.join(suffixes_sorted)}}}")

        out.append(f"  [{side}] " + ", ".join(compact_items))
    return out


def format_deps_compact(pairs: list[tuple[str, str]]) -> str:
    """Group multiple variable names for the same type as Type _a/_b."""
    by_type: dict[str, list[str]] = defaultdict(list)
    for dtype, dvar in pairs:
        if dvar not in by_type[dtype]:
            by_type[dtype].append(dvar)
    parts: list[str] = []
    for dtype in sorted(by_type.keys()):
        vars_str = "/".join(sorted(by_type[dtype]))
        parts.append(f"{dtype} {vars_str}")
    return ", ".join(parts)


def render_system_doc(canon_name: str, entries: list[dict[str, Any]]) -> str:
    side_order = {"Shared": 0, "Server": 1, "Client": 2}
    entries = sorted(entries, key=lambda e: (side_order.get(e["side"], 9), e["file"]))

    domains = [extract_domain(e["file"]) for e in entries]
    oxyd_domains = [d for d in domains if d.startswith("_Oxyd")]
    domain = oxyd_domains[0] if oxyd_domains else domains[0]

    files_by_side: dict[str, list[str]] = defaultdict(list)
    for e in entries:
        files_by_side[e["side"]].append(e["file"])

    class_names = sorted({e["name"] for e in entries})
    dep_systems = [tuple(p) for e in entries for p in e["dep_systems"]]
    dep_queries = [tuple(p) for e in entries for p in e["dep_queries"]]
    sub_events = sorted({ev for e in entries for ev in e["sub_events"]})
    raised_events = sorted({ev for e in entries for ev in e["raised_events"]})

    lines: list[str] = []
    alias = f" ({', '.join(class_names)})" if any(cn != canon_name for cn in class_names) else ""
    lines.append(f"# {canon_name}{alias} | {domain}")
    lines.append("Files:")
    lines.extend(format_files_compact(files_by_side))

    if dep_systems:
        lines.append("Deps: " + format_deps_compact(dep_systems))
    if dep_queries:
        lines.append("Queries: " + format_deps_compact(dep_queries))
    if sub_events:
        lines.append("Sub: " + ", ".join(sub_events))
    if raised_events:
        lines.append("Raise: " + ", ".join(raised_events))

    # Deduplicate public & internal methods per side
    pub_by_side: dict[str, list[dict[str, str]]] = defaultdict(list)
    seen_pub: dict[str, set[str]] = defaultdict(set)
    int_by_side: dict[str, list[str]] = defaultdict(list)
    seen_int: dict[str, set[str]] = defaultdict(set)

    for e in entries:
        side = e["side"]
        for m in e["public_methods"]:
            if m["sig"] not in seen_pub[side]:
                seen_pub[side].add(m["sig"])
                pub_by_side[side].append(m)
        for sig in e["internal_methods"]:
            if sig not in seen_int[side]:
                seen_int[side].add(sig)
                int_by_side[side].append(sig)

    active_pub_sides = [s for s in ("Shared", "Server", "Client") if pub_by_side.get(s)]
    if active_pub_sides:
        lines.append("## Public")
        multi_side = len(active_pub_sides) > 1
        for side in active_pub_sides:
            if multi_side:
                lines.append(f"[{side}]")
            for m in pub_by_side[side]:
                if m["doc"]:
                    lines.append(f"  {m['sig']} // {m['doc']}")
                else:
                    lines.append(f"  {m['sig']}")

    active_int_sides = [s for s in ("Shared", "Server", "Client") if int_by_side.get(s)]
    if active_int_sides:
        lines.append("## Internals")
        multi_side = len(active_int_sides) > 1
        for side in active_int_sides:
            if multi_side:
                lines.append(f"[{side}]")
            for sig in int_by_side[side]:
                lines.append(f"  {sig}")

    return "\n".join(lines) + "\n"


def render_index(grouped: dict[str, list[dict[str, Any]]]) -> str:
    by_domain: dict[str, list[tuple[str, list[str], list[str]]]] = defaultdict(list)

    for canon_name, entries in sorted(grouped.items()):
        domains = [extract_domain(e["file"]) for e in entries]
        oxyd_domains = [d for d in domains if d.startswith("_Oxyd")]
        domain = oxyd_domains[0] if oxyd_domains else domains[0]

        sides = sorted(
            {e["side"] for e in entries},
            key=lambda s: {"Shared": 0, "Server": 1, "Client": 2}.get(s, 9),
        )
        comps: set[str] = set()
        for e in entries:
            for qtype, _ in e["dep_queries"]:
                comps.add(qtype)
            for ev in e["sub_events"]:
                if ev.startswith("[") and "]" in ev:
                    comps.add(ev[1 : ev.index("]")])
        top_comps = sorted(comps)[:4]
        by_domain[domain].append((canon_name, sides, top_comps))

    lines: list[str] = [
        f"# Oxyd14 CodebaseMap Index ({len(grouped)} systems)",
        "# Direct lookup: read CodebaseMap/<SystemName>.txt (strip leading 'Shared', e.g. SharedHandsSystem -> HandsSystem.txt).",
        "# Discovery: grep this file by domain/system/component, or grep CodebaseMap/ for any event or method name.",
        "",
    ]

    sorted_domains = sorted(by_domain.keys(), key=lambda d: (0 if d.startswith("_Oxyd") else 1, d))
    for domain in sorted_domains:
        lines.append(f"[{domain}]")
        for canon_name, sides, top_comps in by_domain[domain]:
            side_str = "/".join(sides)
            comp_str = f" — {', '.join(top_comps)}" if top_comps else ""
            lines.append(f"  {canon_name} [{side_str}]{comp_str}")
        lines.append("")

    return "\n".join(lines)


def scan_cs_files() -> dict[str, tuple[str, Path, int, int]]:
    found: dict[str, tuple[str, Path, int, int]] = {}

    def walk(side: str, directory: Path) -> None:
        try:
            with os.scandir(directory) as it:
                for entry in it:
                    if entry.is_dir(follow_symlinks=False):
                        if entry.name not in IGNORED_DIRS:
                            walk(side, Path(entry.path))
                    elif entry.is_file(follow_symlinks=False) and entry.name.endswith(".cs"):
                        st = entry.stat(follow_symlinks=False)
                        p = Path(entry.path)
                        rel = p.relative_to(REPO_ROOT).as_posix()
                        found[rel] = (side, p, st.st_mtime_ns, st.st_size)
        except OSError:
            pass

    for side, root in SOURCE_ROOTS:
        if root.exists():
            walk(side, root)

    return found


def sha256_text(text: str) -> str:
    return hashlib.sha256(text.encode("utf-8")).hexdigest()


def main() -> int:
    parser = argparse.ArgumentParser(description="Incremental CodebaseMap generator for Oxyd14.")
    parser.add_argument("--force", action="store_true", help="Ignore cache and regenerate everything.")
    args = parser.parse_args()

    t0 = time.perf_counter()
    OUTPUT_DIR.mkdir(parents=True, exist_ok=True)

    cache: dict[str, Any] = {"version": SCHEMA_VERSION, "files": {}, "hashes": {}}
    if not args.force and CACHE_PATH.exists():
        try:
            loaded = json.loads(CACHE_PATH.read_text(encoding="utf-8"))
            if loaded.get("version") == SCHEMA_VERSION:
                cache = loaded
        except (OSError, json.JSONDecodeError):
            pass

    cached_files: dict[str, Any] = cache.get("files", {})
    cached_hashes: dict[str, str] = cache.get("hashes", {})

    disk_files = scan_cs_files()

    parsed_count = 0
    removed_count = 0
    new_cached_files: dict[str, Any] = {}

    for rel_path, (side, abs_path, mtime_ns, size) in disk_files.items():
        prev = cached_files.get(rel_path)
        if prev is not None and prev.get("mtime_ns") == mtime_ns and prev.get("size") == size:
            new_cached_files[rel_path] = prev
        else:
            classes = parse_cs_file(side, abs_path, rel_path)
            new_cached_files[rel_path] = {
                "mtime_ns": mtime_ns,
                "size": size,
                "classes": classes,
            }
            parsed_count += 1

    for old_path in cached_files:
        if old_path not in disk_files:
            removed_count += 1

    all_classes: list[dict[str, Any]] = []
    class_bases: dict[str, set[str]] = defaultdict(set)
    for fdata in new_cached_files.values():
        for cls in fdata["classes"]:
            all_classes.append(cls)
            for b in cls["bases"]:
                class_bases[cls["name"]].add(b)

    system_class_names: set[str] = set()
    for cname, bases in class_bases.items():
        if any(is_known_system_base(b) for b in bases):
            system_class_names.add(cname)

    changed = True
    while changed:
        changed = False
        for cname, bases in class_bases.items():
            if cname not in system_class_names and any(b in system_class_names for b in bases):
                system_class_names.add(cname)
                changed = True

    grouped: dict[str, list[dict[str, Any]]] = defaultdict(list)
    for cls in all_classes:
        if cls["name"] in system_class_names:
            canon = canonical_system_name(cls["name"])
            grouped[canon].append(cls)

    written_count = 0
    deleted_docs = 0
    new_hashes: dict[str, str] = {}

    for canon_name, entries in grouped.items():
        doc_text = render_system_doc(canon_name, entries)
        doc_hash = sha256_text(doc_text)
        fname = f"{canon_name}.txt"
        new_hashes[fname] = doc_hash
        out_path = OUTPUT_DIR / fname
        if args.force or cached_hashes.get(fname) != doc_hash or not out_path.exists():
            out_path.write_text(doc_text, encoding="utf-8", newline="\n")
            written_count += 1

    index_text = render_index(grouped)
    index_hash = sha256_text(index_text)
    new_hashes["_INDEX.txt"] = index_hash
    index_path = OUTPUT_DIR / "_INDEX.txt"
    if args.force or cached_hashes.get("_INDEX.txt") != index_hash or not index_path.exists():
        index_path.write_text(index_text, encoding="utf-8", newline="\n")
        written_count += 1

    for existing in OUTPUT_DIR.glob("*.txt"):
        if existing.name not in new_hashes:
            try:
                existing.unlink()
                deleted_docs += 1
            except OSError:
                pass

    if (
        parsed_count > 0
        or removed_count > 0
        or written_count > 0
        or deleted_docs > 0
        or args.force
        or not CACHE_PATH.exists()
    ):
        CACHE_PATH.write_text(
            json.dumps(
                {
                    "version": SCHEMA_VERSION,
                    "files": new_cached_files,
                    "hashes": new_hashes,
                },
                separators=(",", ":"),
            ),
            encoding="utf-8",
        )

    elapsed = time.perf_counter() - t0
    print(
        f"CodebaseMap: {len(grouped)} systems | "
        f"parsed {parsed_count}/{len(disk_files)} .cs files | "
        f"wrote {written_count} map files, removed {deleted_docs} | "
        f"{elapsed:.2f}s"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
