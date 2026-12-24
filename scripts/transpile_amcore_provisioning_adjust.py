#!/usr/bin/env python3
"""Transpile account/provisioning_adjust_gen.go adjustHardwareSeed/Mixer."""
import os
***REMOVED***
import sys

SRC_DIR = sys.argv[1] if len(sys.argv) > 1 else "/tmp/opencode/amcore-hiro-go-v1.2.0"
REPO_ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SRC = os.path.join(SRC_DIR, "account/provisioning_adjust_gen.go")
DST = os.path.join(REPO_ROOT, "DeezSpoTag.Services/Download/Apple/Account/AppleAccountProvisioningAdjustGenerated.cs")

IDENT_MAP = {
    "fixed": "fixedArr",
    "provCube": "ProvCube",
    "provXorShifts": "ProvXorShifts",
    "provRotl8": "ProvRotl8",
    "negU32": "NegU32",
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
        if s.startswith("uint32(", i):
            j = match_delim(s, i + 6, "(", ")")
            out.append("((uint)(" + tx(s[i + 7:j]) + "))")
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
            if s.startswith("uint32(", j):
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


def extract_function(lines, name):
    start = None
    for idx, line in enumerate(lines):
        if line.startswith(f"func {name}("):
            start = idx
        elif start is not None and line == "}":
            return lines[start + 1:idx]
    raise ValueError(name)


def transpile_body(lines, working_base_cs):
    out = []
    i = 0
    while i < len(lines):
        raw = lines[i]
        line = raw.strip()
        i += 1
        if not line:
            continue
        if line.startswith("initial :="):
            out.append("var initial = (byte[])state.Clone();")
            continue
        if line.startswith("working :="):
            out.append(f"var working = (byte[])AppleAccountTables.{working_base_cs}.Clone();")
            continue
        if line.startswith("var local, fixed"):
            out.append("var local = new byte[64];")
            out.append("var fixedArr = new byte[64];")
            continue
        if line.startswith("for index, adj := range adjustments"):
            # Consume slot/output lines and closing brace of range loop.
            i += 3  # slot line, output+= line, }
            out.append("for (var index = 0; index < adjustments.Length; index++)")
            out.append("{")
            out.append("    var slot = index % output.Length;")
            out.append("    output[slot] = unchecked((byte)(output[slot] + adjustments[index]));")
            out.append("}")
            continue
        if line.startswith("for index := 0;"):
            out.append("for (var index = 0; index < 64; index++)")
            out.append("{")
            continue
        if line.startswith("slot :="):
            out.append("var slot = index % output.Length;")
            continue
        if line.startswith("local[index] =") or line.startswith("fixed[index] ="):
            lhs, rhs = line.split(" = ", 1)
            out.append(f"{tx(lhs)} = ((byte)({tx(rhs)}));")
            continue
        if line.startswith("output[slot] ^="):
            out.append("output[slot] = (byte)(output[slot] ^ working[index] ^ local[index]);")
            continue
        if line == "}":
            out.append("}")
            continue
        if line.startswith("adjustments :="):
            inner = line[line.index("{") + 1:line.rindex("}")]
            elems = [e.strip() for e in inner.split("), byte(")] if False else None
            # Split top-level commas inside the []byte{...} literal.
            parts, depth, cur = [], 0, ""
            for ch in inner:
                if ch in "([{":
                    depth += 1
                elif ch in ")]}":
                    depth -= 1
                if ch == "," and depth == 0:
                    parts.append(cur)
                    cur = ""
                else:
                    cur += ch
            if cur.strip():
                parts.append(cur)
            out.append("byte[] adjustments =")
            out.append("[")
            for p in parts:
                out.append("    " + tx(p.strip().rstrip(",")) + ",")
            out.append("];")
            continue
        m = re.match(r"([A-Za-z_]\w*) := (.+)$", line)
        if m:
            out.append(f"uint {m.group(1)} = {tx(m.group(2))};")
            continue
        assert ":=" not in line, line
        out.append(tx(line) + ";")
    return out


def main():
    lines = open(SRC).read().splitlines()
    out = []
    out.append("// <auto-generated />")
    out.append("// Transpiled from amcore-hiro-go v1.2.0 account/provisioning_adjust_gen.go")
    out.append("// (SyngUp/amcore-hiro-go commit b7345e4325ddd281b621d4f9f2cde5058dc361b0).")
    out.append("// Modified 2026-12-12: translated from Go to C# by a token-level")
    out.append("// transpiler; bodies are emitted inside unchecked blocks to")
    out.append("// preserve Go uint32 wrapping semantics. Do not edit by hand -")
    out.append("// regenerate from the upstream generated Go source instead.")
    out.append("// Upstream is licensed under the GNU AGPL v3; see")
    out.append("// LICENSE.amcore-hiro-go.txt in the sibling FairPlay directory.")
    out.append("")
    out.append("namespace DeezSpoTag.Services.Download.Apple.Account;")
    out.append("")
    out.append("internal static class AppleAccountProvisioningAdjustGenerated")
    out.append("{")
    out.append("    private static uint NegU32(uint x) => unchecked(~x + 1);")
    out.append("")
    out.append("    private static uint ProvCube(uint v)")
    out.append("    {")
    out.append("        unchecked")
    out.append("        {")
    out.append("            v &= 0xFF;")
    out.append("            return (v * v * v) & 0xFF;")
    out.append("        }")
    out.append("    }")
    out.append("")
    out.append("    private static uint ProvXorShifts(uint v, uint left, uint right)")
    out.append("    {")
    out.append("        unchecked")
    out.append("        {")
    out.append("            return ((v << (int)left) ^ (v >> (int)right)) & 0xFF;")
    out.append("        }")
    out.append("    }")
    out.append("")
    out.append("    private static uint ProvRotl8(uint v, uint count)")
    out.append("    {")
    out.append("        unchecked")
    out.append("        {")
    out.append("            v &= 0xFF;")
    out.append("            var c = count & 7;")
    out.append("            return ((v << (int)c) | (v >> (int)(8 - c))) & 0xFF;")
    out.append("        }")
    out.append("    }")
    out.append("")

    for go_name, cs_name, base in [
        ("adjustHardwareSeed", "AdjustHardwareSeed", "AdiProvSeedWorkingBase"),
        ("adjustHardwareMixer", "AdjustHardwareMixer", "AdiProvMixerWorkingBase"),
    ]:
        body = transpile_body(extract_function(lines, go_name), base)
        out.append(f"    internal static void {cs_name}(byte[] state, byte[] output, byte[] parameters)")
        out.append("    {")
        out.append("        unchecked")
        out.append("        {")
        for bline in body:
            out.append("            " + bline if bline else "")
        out.append("        }")
        out.append("    }")
        out.append("")

    out.append("}")
    out.append("")
    with open(DST, "w") as f:
        f.write("\n".join(out))
    print(f"wrote {DST}: {len(out)} lines")


if __name__ == "__main__":
    main()
