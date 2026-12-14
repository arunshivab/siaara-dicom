#!/usr/bin/env bash
# apt-get update on a GitHub-hosted Ubuntu runner, without the Microsoft package source.
#
# The hosted Ubuntu images carry an apt source for packages.microsoft.com
# (/etc/apt/sources.list.d/microsoft-prod.list). When that mirror answers 403, or its Release
# file "is no longer signed", apt-get update fails and the job stops before it builds anything
# (fuzz-asserts, twice in December 2026), although no job here installs anything from it: every
# package the workflows install comes from Ubuntu, and PowerShell and .NET come with the image or
# from setup-dotnet. So, on GitHub-hosted runners only, every apt source that names
# packages.microsoft.com is removed first. A self-hosted machine keeps its own sources: Machine A
# installs PowerShell from that mirror on purpose (claude/ci/machine-a-runbook.md 11.5).
#
#   bash tools/ci/apt-update.sh        # instead of: sudo apt-get update
set -euo pipefail
if [ "${RUNNER_ENVIRONMENT:-}" = "github-hosted" ]; then
  for f in /etc/apt/sources.list.d/*.list /etc/apt/sources.list.d/*.sources; do
    [ -f "$f" ] || continue
    if grep -q 'packages\.microsoft\.com' "$f"; then
      echo "apt: dropping $f (packages.microsoft.com; nothing here installs from it)"
      sudo rm -f -- "$f"
    fi
  done
fi
sudo apt-get update
