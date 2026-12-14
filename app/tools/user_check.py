#!/usr/bin/env python3
# SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.
"""Two OS users against one installed agent, through a headless Chrome (M3 Step 1, B15-B19).

Each user gets their window from siaara-viewer (run as that user); the check then shows that the Blazor circuit acts
as the user who launched it:
  - user A (a SIAARA admin) switches the theme to light in the Settings sheet; A's page shows light after a reload;
  - user B (a SIAARA viewer) still sees dark (personal settings are per user);
  - B changing the store folder (a machine setting) is refused in the sheet with "Only a SIAARA admin".
Linux and macOS, as root, with the agent installed and both users in their groups. Standard library only.

    sudo python3 app/tools/user_check.py CHROME PROGRAM_DIR ADMIN_USER VIEWER_USER OUT_DIR
"""
import os
import subprocess
import sys
import time
import urllib.parse

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from browser_check import Cdp, click, fill, wait_for  # noqa: E402

failures = []


def check(name, ok, detail=""):
    print(("PASS  " if ok else "FAIL  ") + name + (f"  ({detail})" if detail and not ok else ""), flush=True)
    if not ok:
        failures.append(name)


def launch_file(program_dir, user):
    env = "DOTNET_ROOT=" + os.environ.get("DOTNET_ROOT", "")
    p = subprocess.run(["sudo", "-u", user, "env", env, os.path.join(program_dir, "siaara-viewer"), "--no-browser", "--print-launch-file", "--no-wait"],
                       stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, timeout=60)
    lines = [l for l in p.stdout.splitlines() if l.endswith(".html")]
    if p.returncode != 0 or not lines:
        sys.exit(f"siaara-viewer as {user} failed ({p.returncode}): {p.stdout}")
    return lines[-1]


def open_window(chrome, page, out, name, port):
    log = open(f"{out}/chrome-{name}.log", "w")
    proc = subprocess.Popen([chrome, "--headless=new", "--no-sandbox", "--disable-gpu", "--no-first-run", f"--remote-debugging-port={port}",
                             f"--user-data-dir={out}/profile-{name}", "--window-size=1200,800", "about:blank"],
                            stdout=log, stderr=subprocess.STDOUT)
    try:
        c = Cdp(port)
    except RuntimeError:
        proc.terminate()
        log.close()
        print(open(f"{out}/chrome-{name}.log").read()[-4000:])
        raise
    c.call("Page.enable")
    c.call("Runtime.enable")
    c.call("Page.navigate", url="file://" + urllib.parse.quote(page))
    connected = wait_for(c, "!!(window.Blazor) && document.querySelectorAll('button').length > 3", 20)
    check(f"{name}: the window opened and the page is connected", bool(connected))
    time.sleep(1.5)
    return proc, c


def theme(c):
    return c.eval("document.documentElement.getAttribute('data-theme')")


def reload(c):
    c.call("Page.reload")
    time.sleep(1)
    wait_for(c, "!!(window.Blazor) && document.querySelectorAll('button').length > 3", 20)
    time.sleep(1)


def open_settings(c):
    return c.eval("(() => { const b = [...document.querySelectorAll('button')].find(x => x.textContent.trim() == 'Settings'); if (!b) return false; b.click(); return true; })()")


def main():
    if len(sys.argv) < 6:
        sys.exit(__doc__)
    chrome, program_dir, admin, viewer, out = sys.argv[1:6]
    os.makedirs(out, exist_ok=True)
    procs = []
    try:
        pa, a = open_window(chrome, launch_file(program_dir, admin), out, "A-admin", 9341)
        procs.append(pa)
        pb, b = open_window(chrome, launch_file(program_dir, viewer), out, "B-viewer", 9342)
        procs.append(pb)
        check("both start dark", theme(a) == "dark" and theme(b) == "dark", f"A {theme(a)}, B {theme(b)}")

        check("A: Settings opens", bool(open_settings(a)))
        time.sleep(0.8)
        fill(a, ".modal select", "light")
        click(a, ".modal .btn.primary", 1.0)
        reload(a)
        check("A's theme is light after A saved it (the circuit acted as A)", theme(a) == "light", theme(a))
        a.shot(f"{out}/A-light.png")

        reload(b)
        check("B's theme is still dark (A's change went to A's own settings)", theme(b) == "dark", theme(b))

        check("B: Settings opens", bool(open_settings(b)))
        time.sleep(0.8)
        fill(b, ".modal input[type=text]", "/tmp/elsewhere")
        click(b, ".modal .btn.primary", 1.0)
        err = b.eval("(() => { const e = document.querySelector('.modal .err'); return e ? e.textContent : null; })()")
        check("B changing the store folder is refused in the sheet (B is not an admin)", bool(err) and "Only a SIAARA admin" in err, str(err))
        b.shot(f"{out}/B-refused.png")
    finally:
        for p in procs:
            p.terminate()
    print("\n" + ("user check passed" if not failures else f"{len(failures)} check(s) failed: " + "; ".join(failures)))
    sys.exit(1 if failures else 0)


if __name__ == "__main__":
    main()
