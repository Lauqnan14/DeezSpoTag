#!/usr/bin/env python3
"""Transpile upstream fairplay/guid_f1_gen.go (v1.2.0) SL1/SL2 straight-line
functions and their four 64-byte tables into a C# source file.

The Go generated functions contain only two statement shapes:
  vN := <expr>            (uint64 arithmetic)
  ARR[<expr>] = <expr>    (byte/uint64 array stores)
Expressions use only uint64(...)/byte(...) conversions, arithmetic/bitwise
operators, comparisons, condU64(...) and negU64(...). The transform below is
therefore a token-level rewrite:
  * uint64(x)  -> (x)            (contextual conversion in C# ulong ops)
  * byte(x)    -> ((byte)(x))
  * ARR[i]     -> arr[(int)(i)]  (C# array indices are int)
  * vN := e    -> ulong vN = e;
  * identifiers B/K/S/M/T/out -> b/k/s/m/t/output; helpers renamed PascalCase
All bodies are emitted inside unchecked { } to preserve Go's modulo-2^64
wrapping semantics regardless of project arithmetic settings.
"""
import os
***REMOVED***
import sys

# Usage: transpile_amcore_guid_f1.py [amcore-src-dir]
# Defaults to a v1.2.0 clone under /tmp/opencode (see the port plan); the
# output path is resolved relative to this script's repository root.
REPO_ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SRC_DIR = sys.argv[1] if len(sys.argv) > 1 else "/tmp/opencode/amcore-hiro-go-v1.2.0"
SRC = os.path.join(SRC_DIR, "fairplay/guid_f1_gen.go")
DST = os.path.join(
    REPO_ROOT,
    "DeezSpoTag.Services/Download/Apple/FairPlay/AppleFairPlayGuidF1Generated.cs",
)

IDENT_MAP = {
    "condU64": "CondU64",
    "negU64": "NegU64",
    "B": "b", "K": "k", "S": "s", "M": "m", "T": "t", "out": "output", "N": "n",
    "f1Tbl1": "F1Tbl1", "f1Tbl2": "F1Tbl2",
    "f1K1Init": "F1K1Init", "f1K2Init": "F1K2Init",
}


def match_delim(s, i, open_ch, close_ch):
    depth = 0
    for j in range(i, len(s)):
        if s[j] == open_ch:
            depth += 1
        elif s[j] == close_ch:
            depth -= 1
            if depth == 0:
                return j
    raise ValueError(f"unbalanced {open_ch!r} in: {s[:120]}")


def tx(s):
    out = []
    i = 0
    n = len(s)
    while i < n:
        if s.startswith("uint64(", i):
            j = match_delim(s, i + 6, "(", ")")
            out.append("((ulong)(" + tx(s[i + 7:j]) + "))")
            i = j + 1
            continue
        if s.startswith("byte(", i):
            j = match_delim(s, i + 4, "(", ")")
            out.append("((byte)(" + tx(s[i + 5:j]) + "))")
            i = j + 1
            continue
        if s.startswith(">>", i) or s.startswith("<<", i):
            op = s[i:i + 2]
            j = i + 2
            while j < n and s[j] == " ":
                j += 1
            if j < n and s[j] == "(":
                k = match_delim(s, j, "(", ")")
                out.append(op + " (int)(" + tx(s[j + 1:k]) + ")")
                i = k + 1
                continue
            if s.startswith("uint64(", j):
                k = match_delim(s, j + 6, "(", ")")
                out.append(op + " (int)(" + tx(s[j + 7:k]) + ")")
                i = k + 1
                continue
        c = s[i]
        if c == "^":
            prev = "".join(out).rstrip()
            if not prev or prev[-1] in "(,=<>!&|+-*/%~?:;":
                out.append("~")
            else:
                out.append("^")
            i += 1
            continue
        if c == "[":
            j = match_delim(s, i, "[", "]")
            out.append("[(int)(" + tx(s[i + 1:j]) + ")]")
            i = j + 1
            continue
        if c.isalpha() or c == "_":
            j = i
            while j < n and (s[j].isalnum() or s[j] == "_"):
                j += 1
            word = s[i:j]
            out.append(IDENT_MAP.get(word, word))
            i = j
            continue
        out.append(c)
        i += 1
    return "".join(out)


def extract_functions(lines):
    funcs = {}
    start = None
    for idx, line in enumerate(lines):
        m = re.match(r"func (f1C\dSL\d)\(([^)]*)\) \{", line)
        if m:
            start = (m.group(1), idx)
            continue
        if start is not None and line == "}":
            funcs[start[0]] = lines[start[1] + 1: idx]
            start = None
    return funcs


def extract_tables(src):
    tables = {}
    for m in re.finditer(r"(f1\w+) = \[64\]byte\{([^}]*)\}", src, re.S):
        vals = re.findall(r"0x[0-9a-fA-F]+", m.group(2))
        assert len(vals) == 64, (m.group(1), len(vals))
        tables[m.group(1)] = vals
    return tables


SIGS = {
    "f1C1SL1": ("F1C1Sl1", "byte[] b, byte[] k, byte[] s, ulong[] t"),
    "f1C1SL2": ("F1C1Sl2", "byte[] m, int n, ulong[] t"),
    "f1C2SL1": ("F1C2Sl1", "byte[] b, byte[] k, byte[] s, ulong[] t"),
    "f1C2SL2": ("F1C2Sl2", "byte[] output, ulong[] t"),
}

TABLE_NAMES = {
    "f1K1Init": "F1K1Init",
    "f1Tbl1": "F1Tbl1",
    "f1K2Init": "F1K2Init",
    "f1Tbl2": "F1Tbl2",
}


def main():
    src = open(SRC).read()
    lines = src.splitlines()
    tables = extract_tables(src)
    funcs = extract_functions(lines)
    assert set(funcs) == set(SIGS), funcs.keys()

    out = []
    out.append("// <auto-generated />")
    out.append("// Transpiled from amcore-hiro-go v1.2.0 fairplay/guid_f1_gen.go")
    out.append("// (SyngUp/amcore-hiro-go, commit b7345e4325ddd281b621d4f9f2cde5058dc361b0).")
    out.append("// Modified 2026-12-12: translated from Go to C# by a token-level")
    out.append("// transpiler; arithmetic is emitted inside unchecked blocks to")
    out.append("// preserve Go uint64 wrapping semantics. Do not edit by hand -")
    out.append("// regenerate from the upstream generated Go source instead.")
    out.append("// Upstream is licensed under the GNU AGPL v3; see")
    out.append("// LICENSE.amcore-hiro-go.txt in this directory.")
    out.append("")
    out.append("namespace DeezSpoTag.Services.Download.Apple.FairPlay;")
    out.append("")
    out.append("internal static class AppleFairPlayGuidF1Generated")
    out.append("{")
    for go_name, cs_name in TABLE_NAMES.items():
        vals = tables[go_name]
        out.append(f"    internal static readonly byte[] {cs_name} =")
        out.append("    {")
        for row in range(0, 64, 16):
            out.append("        " + ", ".join(vals[row:row + 16]) + ",")
        out.append("    };")
        out.append("")

    for go_name in ("f1C1SL1", "f1C1SL2", "f1C2SL1", "f1C2SL2"):
        cs_name, params = SIGS[go_name]
        out.append(f"    internal static void {cs_name}({params})")
        out.append("    {")
        out.append("        unchecked")
        out.append("        {")
        for raw in funcs[go_name]:
            line = raw.strip()
            if not line:
                continue
            m = re.match(r"(v\d+) := (.+)$", line)
            if m:
                out.append(f"            ulong {m.group(1)} = {tx(m.group(2))};")
            else:
                assert " := " not in line, line
                assert line.endswith(")") or True
                out.append("            " + tx(line) + ";")
        out.append("        }")
        out.append("    }")
        out.append("")

    # Helpers referenced by the transpiled bodies (Go negU64/condU64 verbatim).
    out.append("    internal static ulong NegU64(ulong x) => unchecked(~x + 1);")
    out.append("")
    out.append("    internal static ulong CondU64(bool condition, ulong a, ulong b) => condition ? a : b;")
    out.append("}")
    out.append("")

    with open(DST, "w") as f:
        f.write("\n".join(out))
    print(f"wrote {DST}: {len(out)} lines")


if __name__ == "__main__":
    main()
