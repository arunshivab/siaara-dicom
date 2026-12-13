#!/usr/bin/env python3
# SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.
"""Real install check of the SIAARA agent as a system service (M3 Step 1, stage 5).

Runs on a throw-away machine as administrator / root (CI runners): install with the defaults
(the recovery key's check group is typed back from what the installer shows), status as the
installing user, a user outside the groups refused, restart, update (install again), uninstall
(data kept), install again onto the kept data, and a final uninstall. Standard library only.

    sudo DOTNET_ROOT=/usr/lib/dotnet python3 app/tools/install_check.py PUBLISHED_FOLDER [--user NAME] [--outsider NAME]

Windows (an elevated shell): python app/tools/install_check.py PUBLISHED_FOLDER
"""
import os
import re
import subprocess
import sys
import time

WINDOWS = os.name == "nt"
MAC = sys.platform == "darwin"
EXE = ".exe" if WINDOWS else ""


def program_dir():
    if WINDOWS:
        return os.path.join(os.environ["ProgramFiles"], "SIAARA")
    return "/usr/local/siaara" if MAC else "/opt/siaara"


def step(name):
    print(f"\n=== {name}", flush=True)


def run(args, user=None, check=True, timeout=180):
    if user and not WINDOWS:
        # sudo -u reads the user's groups afresh from the group database (new memberships count).
        args = ["sudo", "-u", user, "env", "DOTNET_ROOT=" + os.environ.get("DOTNET_ROOT", "")] + args
    print("$ " + " ".join(args), flush=True)
    p = subprocess.run(args, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, timeout=timeout)
    print(p.stdout, flush=True)
    if check and p.returncode != 0:
        sys.exit(f"FAILED ({p.returncode}): {' '.join(args)}")
    return p.returncode, p.stdout


def install(agent, extra=()):
    """Runs install, answering the recovery key's check with its last group."""
    args = [agent, "install", "--yes", *extra]
    print("$ " + " ".join(args), flush=True)
    p = subprocess.Popen(args, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    out = []
    shown = False
    for line in p.stdout:
        out.append(line)
        m = re.match(r"^\s{4}([A-Z2-7]{7}(?:-[A-Z2-7]{7}){7}-[A-Z2-7]{5})\s*$", line)
        if m:
            shown = True
            print("    <recovery key shown; not printed in the CI log>", flush=True)
            p.stdin.write(m.group(1).split("-")[-1] + "\n")
            p.stdin.flush()
        else:
            print(line, end="", flush=True)
    code = p.wait(timeout=300)
    return code, "".join(out), shown


def main():
    if len(sys.argv) < 2:
        sys.exit(__doc__)
    published = os.path.abspath(sys.argv[1])
    user = None
    outsider = None
    rest = sys.argv[2:]
    for i, a in enumerate(rest):
        if a == "--user":
            user = rest[i + 1]
        if a == "--outsider":
            outsider = rest[i + 1]
    agent = os.path.join(published, "siaara-agent" + EXE)
    installed = os.path.join(program_dir(), "siaara-agent" + EXE)

    step("install (new)")
    code, out, shown = install(agent)
    if code != 0 or not shown or "installed and running" not in out:
        sys.exit("install failed")

    step("status as the installing user")
    if WINDOWS:
        # Windows reads groups at sign-in: the runner's token does not hold the new group yet; the
        # agent answering at all is the check here (install waited for it).
        run(["sc", "query", "SiaaraAgent"])
    else:
        _, out = run([installed, "status", "--mode", "service"], user=user)
        if '"state": "running"' not in out:
            sys.exit("status does not say running")

    if outsider and not WINDOWS:
        step("a user outside the groups is refused")
        code, out = run([installed, "status", "--mode", "service"], user=outsider, check=False)
        if code != 6 or "may not use the SIAARA agent" not in out:
            sys.exit(f"outsider not refused as expected (exit {code})")

    step("restart")
    run([installed, "restart"])

    step("update (install again on an installed computer)")
    t0 = time.monotonic()
    code, out, _ = install(agent)
    took = time.monotonic() - t0
    print(f"update took {took:.1f} s (target under 10 s, B11)")
    if code != 0 or "Updated" not in out:
        sys.exit("update failed")

    step("uninstall (data kept)")
    run([agent, "uninstall"])
    data = os.path.join(os.environ["ProgramData"], "Siaara") if WINDOWS else (
        "/Library/Application Support/Siaara" if MAC else "/var/lib/siaara")
    if not os.path.exists(os.path.join(data, "keys", "keyring.json")):
        sys.exit("uninstall did not keep the key ring")
    if os.path.exists(program_dir()):
        sys.exit("uninstall left the program folder")

    step("install again onto the kept data")
    code, out, shown = install(agent)
    if code != 0 or shown or "Using the data kept" not in out:
        sys.exit("reinstall onto kept data failed")
    if not WINDOWS:
        _, out = run([installed, "status", "--mode", "service"], user=user)
        if '"state": "running"' not in out:
            sys.exit("status after reinstall does not say running")

    step("final uninstall")
    run([agent, "uninstall"])
    print("\nInstall check passed.")


if __name__ == "__main__":
    main()
