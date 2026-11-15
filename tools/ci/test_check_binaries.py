#!/usr/bin/env python3
"""Unit tests of tools/ci/check_binaries.py with mocked tool output (standard library only).

    python3 -I tools/ci/test_check_binaries.py        (ctest: ci_check_binaries)

Covers the symbols check: a single-architecture library, and a universal macOS library whose
slices are read one by one with nm -arch (R-242), so a symbol missing from one slice fails.
"""
import contextlib
import io
import os
import sys
import tempfile
import types
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import check_binaries  # noqa: E402

BASE = ["siaara_open", "siaara_close", "siaara_version_string"]


def nm(names, arch=None):
    head = "/tmp/libsiaara.dylib (for architecture %s):\n" % arch if arch else ""
    return head + "".join("_%s\n" % n for n in names)


class Symbols(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.baseline = os.path.join(self.tmp.name, "exported_symbols.txt")
        with open(self.baseline, "w", encoding="utf-8") as f:
            f.write("# baseline\n" + "\n".join(BASE) + "\n")
        self.header = os.path.join(self.tmp.name, "siaara.h")
        with open(self.header, "w", encoding="utf-8") as f:
            f.write("".join("SIAARA_API int SIAARA_CALL %s(void);\n" % n for n in BASE))
        self.calls = []
        self.outputs = {}
        self.orig_run, self.orig_base = check_binaries.run, check_binaries.BASELINE
        check_binaries.run = self.fake_run
        check_binaries.BASELINE = self.baseline

    def tearDown(self):
        check_binaries.run, check_binaries.BASELINE = self.orig_run, self.orig_base

    def fake_run(self, cmd):
        self.calls.append(cmd)
        key = tuple(cmd[:-1])
        if key not in self.outputs:
            raise AssertionError("unexpected command %r" % (cmd,))
        return self.outputs[key]

    def check(self, osname="macos", update=False):
        args = types.SimpleNamespace(os=osname, library="/tmp/libsiaara.dylib", update=update, header=self.header)
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            rc = check_binaries.cmd_symbols(args)
        return rc, out.getvalue()

    def universal(self, x86, arm):
        self.outputs[("lipo", "-archs")] = "x86_64 arm64\n"
        self.outputs[("nm", "-gU", "-j", "-arch", "x86_64")] = nm(x86, "x86_64")
        self.outputs[("nm", "-gU", "-j", "-arch", "arm64")] = nm(arm, "arm64")

    def test_universal_both_slices_match(self):
        self.universal(BASE, BASE)
        rc, out = self.check()
        self.assertEqual(rc, 0, out)
        self.assertIn("match the baseline [x86_64]", out)
        self.assertIn("match the baseline [arm64]", out)
        self.assertIn(["nm", "-gU", "-j", "-arch", "x86_64", "/tmp/libsiaara.dylib"], self.calls)
        self.assertIn(["nm", "-gU", "-j", "-arch", "arm64", "/tmp/libsiaara.dylib"], self.calls)

    def test_symbol_missing_from_one_slice_fails(self):
        self.universal(BASE, BASE[:-1])
        rc, out = self.check()
        self.assertEqual(rc, 1)
        self.assertIn("removed from the C ABI [arm64]", out)
        self.assertIn("- siaara_version_string", out)
        self.assertIn("declared in the header but not exported [arm64]", out)
        self.assertIn("match the baseline [x86_64]", out)

    def test_extra_or_foreign_symbol_in_one_slice_fails(self):
        self.universal(BASE + ["siaara_new"], BASE + ["_ZN3foo3barEv"])
        rc, out = self.check()
        self.assertEqual(rc, 1)
        self.assertIn("added that are not in the baseline [x86_64]", out)
        self.assertIn("outside the C API [arm64]", out)

    def test_update_refuses_slices_that_differ(self):
        self.universal(BASE, BASE[:-1])
        rc, out = self.check(update=True)
        self.assertEqual(rc, 1)
        self.assertIn("slices export different symbols", out)

    def test_single_architecture_macos(self):
        self.outputs[("lipo", "-archs")] = "arm64\n"
        self.outputs[("nm", "-gU", "-j")] = nm(BASE)
        rc, out = self.check()
        self.assertEqual(rc, 0, out)
        self.assertNotIn("[", out)

    def test_linux(self):
        self.outputs[("nm", "-D", "--defined-only", "--format=posix")] = "".join(
            "%s T 0000 10\n" % n for n in BASE[:-1])
        rc, out = self.check(osname="linux")
        self.assertEqual(rc, 1)
        self.assertIn("- siaara_version_string", out)


if __name__ == "__main__":
    unittest.main(verbosity=1)
