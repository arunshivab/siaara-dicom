#!/usr/bin/env python3
"""Release-gate checks on built binaries (standard library only).

  deps     Every runtime dependency of the given binaries must be on the per-OS allow-list in
           tools/ci/deps_allowlist.json (readelf -d on Linux, otool -L on macOS, dumpbin
           /dependents on Windows). Entries on the deny list (on Linux: libssl, libcrypto - the
           system OpenSSL is loaded with dlopen at run time, never linked) always fail.

               python3 tools/ci/check_binaries.py deps build/libsiaara.so build/tools/siaara-dump

  symbols  The shared library may export only C API symbols (siaara_*), and the exported set must
           equal the committed baseline tools/ci/abi/exported_symbols.txt (a universal macOS
           library: every slice on its own, nm -arch <slice>): a removal breaks
           callers, an addition must be planned (update the baseline in the same change with
           --update and review the diff).

               python3 tools/ci/check_binaries.py symbols build/libsiaara.so
               python3 tools/ci/check_binaries.py symbols --update build/libsiaara.so

  hardening  Checks the security properties of the given binaries (review R-014): Linux (readelf):
           full RELRO (GNU_RELRO + BIND_NOW), non-executable stack, PIE/DSO, stack protector
           references; with --fortify, _FORTIFY_SOURCE wrappers (__*_chk) referenced; unless
           --no-cfi, the .note.gnu.property feature bits the linker recorded for the whole binary:
           IBT and SHSTK on x86-64 (CET), BTI and PAC on ARM64 (review R-134). Windows
           (dumpbin /headers /loadconfig): DYNAMICBASE, NX, Control Flow Guard, and on x64 high
           entropy VA and CET compatibility. macOS (otool): PIE executables, no executable stack.

               python3 tools/ci/check_binaries.py hardening build/libsiaara.so build/tools/siaara-dump

  --profile release (deps): additionally denies the C/C++ runtime libraries that release builds
           link statically (libstdc++/libgcc_s on Linux, the MSVC runtime DLLs on Windows).

  list     Prints the dependencies of the given binaries (for the SBOM script).
"""
import argparse
import fnmatch
import json
import os
import platform
import re
import shutil
import struct
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ALLOWLIST = os.path.join(HERE, "deps_allowlist.json")
BASELINE = os.path.join(HERE, "abi", "exported_symbols.txt")
EXPORT_PREFIX = "siaara_"



def _shown(path):
    """The path relative to the working folder when it can be (on Windows a file on another drive
    has no relative path), else the absolute path."""
    try:
        return os.path.relpath(path)
    except ValueError:
        return os.path.abspath(path)

def host_os():
    s = platform.system()
    return {"Linux": "linux", "Darwin": "macos", "Windows": "windows"}.get(s, s.lower())


def run(cmd):
    p = subprocess.run(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, check=False)
    out = p.stdout.decode("utf-8", "replace")
    if p.returncode != 0:
        raise RuntimeError("%s failed (%d):\n%s" % (" ".join(cmd), p.returncode, out))
    return out


def dumpbin():
    exe = shutil.which("dumpbin") or shutil.which("dumpbin.exe")
    if not exe:
        raise RuntimeError("dumpbin not found: run from a Visual Studio developer environment")
    return exe


def dependencies(path, osname):
    """Runtime library dependencies recorded in the binary."""
    if osname == "linux":
        out = run(["readelf", "-d", "-W", path])
        return re.findall(r"\(NEEDED\)\s+Shared library: \[([^\]]+)\]", out)
    if osname == "macos":
        out = run(["otool", "-L", path])
        # Dependency lines are indented. The other lines are headers: "<path>:" for a thin
        # binary, and "<path> (architecture x86_64):" once per slice for a universal one.
        deps = []
        for ln in out.splitlines():
            if not ln[:1].isspace() or not ln.strip():
                continue
            d = ln.strip().split(" (")[0]
            if d not in deps:
                deps.append(d)
        # A dylib lists its own install name first (in every slice).
        own = {ln.strip() for ln in run(["otool", "-D", path]).splitlines()
               if ln[:1].isspace() or not ln.rstrip().endswith(":")}
        return [d for d in deps if d not in own]
    if osname == "windows":
        out = run([dumpbin(), "/nologo", "/dependents", path])
        deps = []
        started = False
        for ln in out.splitlines():
            s = ln.strip()
            if "has the following dependencies" in s:
                started = True
                continue
            if started:
                if s.lower().startswith("summary"):
                    break
                if s.lower().endswith(".dll"):
                    deps.append(s)
        return deps
    raise RuntimeError("unsupported OS " + osname)


def exported_symbols(path, osname):
    if osname == "linux":
        out = run(["nm", "-D", "--defined-only", "--format=posix", path])
        return sorted({ln.split()[0].split("@")[0] for ln in out.splitlines() if ln.strip()})
    if osname == "macos":
        # A universal binary lists each slice after a "<path> (for architecture ...):" header;
        # cmd_symbols reads each slice on its own (exported_symbols_by_slice).
        return _nm_names(run(["nm", "-gU", "-j", path]))
    if osname == "windows":
        out = run([dumpbin(), "/nologo", "/exports", path])
        names = set()
        in_table = False
        for ln in out.splitlines():
            if re.match(r"\s*ordinal\s+hint\s+RVA\s+name", ln):
                in_table = True
                continue
            if in_table:
                if ln.strip().lower().startswith("summary"):
                    break
                m = re.match(r"\s*\d+\s+[0-9A-Fa-f]+\s+[0-9A-Fa-f]+\s+(\S+)", ln)
                if m:
                    names.add(m.group(1))
        return sorted(names)
    raise RuntimeError("unsupported OS " + osname)


def _nm_names(out):
    names = set()
    for ln in out.splitlines():
        t = ln.strip()
        if not t or t.endswith(":"):
            continue
        names.add(t[1:] if t.startswith("_") else t)
    return sorted(names)


def exported_symbols_by_slice(path, osname):
    """{slice: sorted exported names}. One entry ("") except for a universal macOS library, which
    gets one entry per architecture that lipo -archs lists, each read with nm -arch (R-242): a
    symbol missing from one slice must not hide behind the other slice's list."""
    if osname == "macos":
        archs = run(["lipo", "-archs", path]).split()
        if len(archs) > 1:
            return {a: _nm_names(run(["nm", "-gU", "-j", "-arch", a, path])) for a in archs}
    return {"": exported_symbols(path, osname)}


def cmd_deps(args):
    osname = args.os or host_os()
    with open(ALLOWLIST, encoding="utf-8") as f:
        cfg = json.load(f)[osname]
    allow, deny = cfg["allow"], list(cfg.get("deny", []))
    if args.profile == "release":
        deny += cfg.get("deny_release", [])
    fold = (lambda s: s.lower()) if osname == "windows" else (lambda s: s)
    bad = 0
    for path in args.binaries:
        deps = dependencies(path, osname)
        print("%s:" % path)
        for d in deps:
            name = fold(d)
            denied = any(fnmatch.fnmatchcase(name, fold(p)) or fnmatch.fnmatchcase(os.path.basename(name), fold(p)) for p in deny)
            allowed = any(fnmatch.fnmatchcase(name, fold(p)) for p in allow)
            verdict = "DENIED" if denied else ("ok" if allowed else "NOT ALLOWED")
            print("  %-60s %s" % (d, verdict))
            if denied or not allowed:
                bad += 1
    if bad:
        print("%d dependency problem(s); allow-list: %s" % (bad, _shown(ALLOWLIST)))
        return 1
    return 0


def compare_symbols(syms, base, declared, label=""):
    """Problems of one slice's exported set against the baseline, as printable lines."""
    where = " [%s]" % label if label else ""
    lines = []
    foreign = [x for x in syms if not x.startswith(EXPORT_PREFIX)]
    removed = sorted(set(base) - set(syms))
    added = sorted(set(syms) - set(base))
    if foreign:
        lines.append("exported symbols outside the C API%s (%d):" % (where, len(foreign)))
        lines += ["  " + x for x in foreign[:50]]
    if removed:
        lines.append("symbols removed from the C ABI%s (breaks existing callers):" % where)
        lines += ["  - " + x for x in removed]
    if added:
        lines.append("symbols added that are not in the baseline%s (update %s if planned):" % (where, _shown(BASELINE)))
        lines += ["  + " + x for x in added]
    if declared is not None:
        missing = sorted(declared - set(syms))
        if missing:
            lines.append("declared in the header but not exported%s:" % where)
            lines += ["  ! " + x for x in missing]
    return lines


def cmd_symbols(args):
    osname = args.os or host_os()
    slices = exported_symbols_by_slice(args.library, osname)
    if args.update:
        sets = {tuple(v) for v in slices.values()}
        if len(sets) != 1:
            print("refusing to write a baseline: the slices export different symbols (%s)" % ", ".join(sorted(slices)))
            return 1
        syms = list(sets.pop())
        foreign = [x for x in syms if not x.startswith(EXPORT_PREFIX)]
        if foreign:
            print("refusing to write a baseline with non-%s symbols: %s" % (EXPORT_PREFIX, foreign[:20]))
            return 1
        os.makedirs(os.path.dirname(BASELINE), exist_ok=True)
        with open(BASELINE, "w", encoding="utf-8", newline="\n") as f:
            f.write("# Exported symbols of the siaara shared library (C ABI). Generated by\n")
            f.write("# tools/ci/check_binaries.py symbols --update; review every change.\n")
            for x in syms:
                f.write(x + "\n")
        print("wrote %d symbols to %s" % (len(syms), BASELINE))
        return 0
    with open(BASELINE, encoding="utf-8") as f:
        base = sorted(ln.strip() for ln in f if ln.strip() and not ln.startswith("#"))
    declared = None
    if args.header:
        with open(args.header, encoding="utf-8") as f:
            declared = set(re.findall(r"SIAARA_CALL\s+(" + EXPORT_PREFIX + r"\w+)\s*\(", f.read()))
    rc = 0
    for label in sorted(slices):
        lines = compare_symbols(slices[label], base, declared, label)
        for ln in lines:
            print(ln)
        if lines:
            rc = 1
        else:
            print("%d exported symbols match the baseline%s" % (len(slices[label]), " [%s]" % label if label else ""))
    return rc


def elf_feature_bits(path):
    """Reads the GNU property note (.note.gnu.property) of an ELF file without external tools.

    Returns (machine, bits): e_machine and the *_FEATURE_1_AND bits of that machine (x86: 1 IBT,
    2 SHSTK; AArch64: 1 BTI, 2 PAC), 0 when there is no such note. The linker keeps a bit only when
    every object linked in has it, so a set bit means the whole binary was built with the feature.
    """
    with open(path, "rb") as f:
        data = f.read()
    if data[:4] != b"\x7fELF":
        raise RuntimeError("%s is not an ELF file" % path)
    is64 = data[4] == 2
    end = "<" if data[5] == 1 else ">"
    machine = struct.unpack_from(end + "H", data, 18)[0]
    if is64:
        phoff, = struct.unpack_from(end + "Q", data, 32)
        phentsize, phnum = struct.unpack_from(end + "HH", data, 54)
    else:
        phoff, = struct.unpack_from(end + "I", data, 28)
        phentsize, phnum = struct.unpack_from(end + "HH", data, 42)
    want = {3: 0xC0000002, 62: 0xC0000002, 183: 0xC0000000}.get(machine)  # EM_386, EM_X86_64, EM_AARCH64
    bits = 0
    for i in range(phnum):
        ph = phoff + i * phentsize
        if is64:
            p_type, _flags, off, _va, _pa, filesz, _memsz, align = struct.unpack_from(end + "IIQQQQQQ", data, ph)
        else:
            p_type, off, _va, _pa, filesz, _memsz, _flags, align = struct.unpack_from(end + "IIIIIIII", data, ph)
        if p_type not in (4, 0x6474E553):  # PT_NOTE, PT_GNU_PROPERTY
            continue
        align = 8 if align == 8 else 4
        pos, stop = off, min(off + filesz, len(data))
        while pos + 12 <= stop:
            namesz, descsz, ntype = struct.unpack_from(end + "III", data, pos)
            name_at = pos + 12
            # Name and descriptor are padded so that each ends on the note alignment, counted
            # from the start of the note (the 12-byte header included).
            desc_at = pos + ((12 + namesz + align - 1) & ~(align - 1))
            nxt = desc_at + ((descsz + align - 1) & ~(align - 1))
            if desc_at + descsz > stop:
                break
            if ntype == 5 and data[name_at:name_at + namesz] == b"GNU\0":  # NT_GNU_PROPERTY_TYPE_0
                q, qend = desc_at, desc_at + descsz
                while q + 8 <= qend:
                    pr_type, pr_size = struct.unpack_from(end + "II", data, q)
                    if pr_type == want and pr_size >= 4 and q + 8 + 4 <= qend:
                        bits |= struct.unpack_from(end + "I", data, q + 8)[0]
                    q += 8 + ((pr_size + align - 1) & ~(align - 1))
            pos = nxt
    return machine, bits


def hardening_problems(path, osname, fortify, cfi=True):
    problems = []
    if osname == "linux":
        hdr = run(["readelf", "-hlW", path])
        dyn = run(["readelf", "-dW", path])
        syms = run(["readelf", "-sW", path])  # .dynsym and .symtab (i386 PIC uses __stack_chk_fail_local)
        if "GNU_RELRO" not in hdr:
            problems.append("no GNU_RELRO segment (-z relro)")
        if not re.search(r"\(FLAGS\).*BIND_NOW|\(FLAGS_1\).*NOW", dyn):
            problems.append("no BIND_NOW (-z now): only partial RELRO")
        m = re.search(r"GNU_STACK\s+\S+\s+\S+\s+\S+\s+\S+\s+\S+\s+(\S+)", hdr)
        if not m:
            problems.append("no GNU_STACK header (stack executable by default)")
        elif "E" in m.group(1):
            problems.append("executable stack (GNU_STACK %s)" % m.group(1))
        if not re.search(r"Type:\s+DYN", hdr):
            problems.append("not position independent (ELF type is not DYN)")
        if "__stack_chk_fail" not in syms:
            problems.append("no stack protector references (__stack_chk_fail)")
        if fortify and not re.search(r"__\w+_chk\b", syms.replace("__stack_chk_fail", "")):
            problems.append("no _FORTIFY_SOURCE wrappers (__*_chk) referenced")
        if cfi:
            # Control-flow protection (cmake/SiaaraHardening.cmake: -fcf-protection=full on x86,
            # -mbranch-protection=standard on Linux ARM64), as the linker recorded it for the
            # whole binary. Other machines have no such flag; Apple platforms leave it off on
            # purpose and are not checked here (osname is "macos" there).
            # 32-bit x86 is not checked either: Linux has no user-space CET there and the i386
            # system start files carry no marking, so the linker drops it whatever we compile.
            machine, bits = elf_feature_bits(path)
            if machine == 62:
                if not bits & 1:
                    problems.append("no CET indirect branch tracking (x86 feature IBT; -fcf-protection=full)")
                if not bits & 2:
                    problems.append("no CET shadow stack marking (x86 feature SHSTK; -fcf-protection=full)")
            elif machine == 183:
                if not bits & 1:
                    problems.append("no branch target identification (AArch64 feature BTI; -mbranch-protection=standard)")
                if not bits & 2:
                    problems.append("no pointer authentication marking (AArch64 feature PAC; -mbranch-protection=standard)")
    elif osname == "windows":
        out = run([dumpbin(), "/nologo", "/headers", "/loadconfig", path])
        machine_x64 = "8664 machine (x64)" in out
        if "Dynamic base" not in out:
            problems.append("not /DYNAMICBASE")
        if "NX compatible" not in out:
            problems.append("not /NXCOMPAT")
        if "Control Flow Guard" not in out and "Guard" not in out:
            problems.append("no Control Flow Guard (/guard:cf)")
        if machine_x64 and "High Entropy Virtual Addresses" not in out:
            problems.append("not /HIGHENTROPYVA")
        if machine_x64 and "CET compatible" not in out:
            problems.append("not /CETCOMPAT")
    elif osname == "macos":
        out = run(["otool", "-hv", path])
        # One header row per slice of a universal binary: every executable slice must be PIE.
        rows = [ln for ln in out.splitlines() if "MH_MAGIC" in ln]
        if not rows:
            problems.append("no Mach-O header in otool -hv output")
        if any("EXECUTE" in r and "PIE" not in r for r in rows):
            problems.append("executable is not PIE")
        if "ALLOW_STACK_EXECUTION" in out:
            problems.append("stack execution allowed")
    return problems


def cmd_hardening(args):
    osname = args.os or host_os()
    bad = 0
    for path in args.binaries:
        p = hardening_problems(path, osname, args.fortify, not args.no_cfi)
        print("%s: %s" % (path, "ok" if not p else "; ".join(p)))
        bad += len(p)
    return 1 if bad else 0


def cmd_list(args):
    osname = args.os or host_os()
    result = {p: dependencies(p, osname) for p in args.binaries}
    print(json.dumps(result, indent=2))
    return 0


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--os", choices=["linux", "macos", "windows"], help="default: the host OS")
    sub = ap.add_subparsers(dest="cmd", required=True)
    d = sub.add_parser("deps")
    d.add_argument("--profile", choices=["default", "release"], default="default")
    d.add_argument("binaries", nargs="+")
    h = sub.add_parser("hardening")
    h.add_argument("--fortify", action="store_true", help="require _FORTIFY_SOURCE wrappers (Linux)")
    h.add_argument("--no-cfi", action="store_true",
                   help="skip the CET (x86) / BTI+PAC (ARM64) property note check (Linux; for builds without SIAARA_HARDENING)")
    h.add_argument("binaries", nargs="+")
    s = sub.add_parser("symbols")
    s.add_argument("--update", action="store_true")
    s.add_argument("--header", help="also check that every SIAARA_API function declared here is exported")
    s.add_argument("library")
    lst = sub.add_parser("list")
    lst.add_argument("binaries", nargs="+")
    args = ap.parse_args()
    try:
        return {"deps": cmd_deps, "symbols": cmd_symbols, "hardening": cmd_hardening, "list": cmd_list}[args.cmd](args)
    except RuntimeError as e:
        print(str(e))
        return 2


if __name__ == "__main__":
    sys.exit(main())
