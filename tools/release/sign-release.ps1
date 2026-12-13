<#
.SYNOPSIS
  Signs a SIAARA draft release on the owner's own computer and attaches the two signatures.

.DESCRIPTION
  The release key never leaves this computer (Arun, 18 Nov and 3 Dec 2026). For the draft release
  of the given tag this script:
    1. checks that the release is still a draft;
    2. downloads Siaara.<label>.nupkg and SHA256SUMS into a new folder;
    3. signs both with the release key (ssh-keygen asks for the passphrase, once per file);
    4. verifies both signatures against .github/release-signers of the tagged commit, whose key
       must have the pinned fingerprint;
    5. attaches Siaara.<label>.nupkg.sig and SHA256SUMS.sig to the draft (replacing older ones).
  SHA256SUMS lists every archive, so its signature covers them. Then publish the draft by hand.
  Needs only Windows PowerShell 5.1, the GitHub CLI (gh, signed in) and the OpenSSH client that
  comes with Windows.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\release\sign-release.ps1 -Tag v0.1.0
#>
param(
    [Parameter(Mandatory = $true)][string]$Tag,
    [string]$Repo = "arunshivab/siaara-dicom",
    [string]$Key = (Join-Path $HOME ".ssh\siaara-release"),
    [string]$WorkDir = (Join-Path $HOME "siaara-release-sign")
)
$ErrorActionPreference = "Stop"
$Fingerprint = "SHA256:HzPifyVAJG0OGEi+Uw1ceVb7C44jrOoIWMIHlzc8Z5M"   # as in publish-package.yml

function Fail([string]$Message) { Write-Host "ERROR: $Message" -ForegroundColor Red; exit 1 }
function Run([string]$What) {
    # cmd /c keeps redirections byte-exact (Windows PowerShell 5.1 re-encodes its own pipes).
    cmd /c $What
    if ($LASTEXITCODE -ne 0) { Fail "this step failed: $What" }
}

if ($Tag -notmatch '^v[0-9]+\.[0-9]+\.[0-9]+(-rc\.[1-9][0-9]*)?$') { Fail "'$Tag' is not a release tag (vX.Y.Z or vX.Y.Z-rc.N)" }
$Label = $Tag.Substring(1)
foreach ($tool in "gh", "ssh-keygen") {
    if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) { Fail "$tool is not installed or not on PATH" }
}
if (-not (Test-Path -LiteralPath $Key)) { Fail "the release key is not at $Key" }

Write-Host "1. Is $Tag still a draft?"
$isDraft = (gh release view $Tag --repo $Repo --json isDraft --jq .isDraft)
if ($LASTEXITCODE -ne 0) { Fail "there is no release $Tag in $Repo" }
if ($isDraft -ne "true") { Fail "$Tag is already published: sign a draft only" }

$dir = Join-Path $WorkDir $Label
if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
New-Item -ItemType Directory -Path $dir | Out-Null
$pkg = Join-Path $dir "Siaara.$Label.nupkg"
$sums = Join-Path $dir "SHA256SUMS"
$signers = Join-Path $dir "release-signers"

Write-Host "2. Downloading the package and SHA256SUMS into $dir"
Run "gh release download $Tag --repo $Repo --dir `"$dir`" --pattern Siaara.$Label.nupkg --pattern SHA256SUMS"
$listed = Select-String -LiteralPath $sums -SimpleMatch " Siaara.$Label.nupkg"
if (-not $listed) { Fail "SHA256SUMS does not list Siaara.$Label.nupkg" }
$want = ($listed.Line -split '\s+')[0].ToLower()
$have = (Get-FileHash -Algorithm SHA256 -LiteralPath $pkg).Hash.ToLower()
if ($want -ne $have) { Fail "the downloaded package does not match SHA256SUMS" }

Write-Host "3. Signing (ssh-keygen asks for the key's passphrase for each file)"
foreach ($f in $pkg, $sums) {
    Remove-Item -LiteralPath "$f.sig" -ErrorAction SilentlyContinue
    ssh-keygen -Y sign -f $Key -n siaara-release $f
    if ($LASTEXITCODE -ne 0) { Fail "signing $f failed" }
}

Write-Host "4. Checking both signatures against .github/release-signers of $Tag (pinned key)"
Run "gh api `"repos/$Repo/contents/.github/release-signers?ref=$Tag`" -H `"Accept: application/vnd.github.raw`" > `"$signers`""
$line = Get-Content -LiteralPath $signers | Where-Object { $_ -match '^release@siaara\s' } | Select-Object -First 1
if (-not $line) { Fail ".github/release-signers of $Tag has no release@siaara line" }
$pub = Join-Path $dir "signer.pub"
# The line is: release@siaara namespaces="siaara-release" <key type> <key> [comment] (as check_signers.sh reads it)
$parts = $line.Trim() -split '\s+'
if ($parts.Count -lt 4 -or $parts[0] -ne 'release@siaara' -or $parts[1] -ne 'namespaces="siaara-release"') {
    Fail ".github/release-signers of $Tag is not 'release@siaara namespaces=""siaara-release"" <type> <key>'"
}
[System.IO.File]::WriteAllText($pub, ($parts[2] + " " + $parts[3] + "`n"), (New-Object System.Text.UTF8Encoding $false))
$fp = (ssh-keygen -lf $pub) -split '\s+'
if ($fp[1] -ne $Fingerprint) { Fail "release-signers holds key $($fp[1]), not the pinned $Fingerprint" }
foreach ($f in $pkg, $sums) {
    Run "ssh-keygen -Y verify -f `"$signers`" -I release@siaara -n siaara-release -s `"$f.sig`" < `"$f`""
}

Write-Host "5. Attaching the two signatures to the draft"
Run "gh release upload $Tag `"$pkg.sig`" `"$sums.sig`" --repo $Repo --clobber"

Write-Host ""
Write-Host "Done: $Tag carries Siaara.$Label.nupkg.sig and SHA256SUMS.sig, both verified." -ForegroundColor Green
Write-Host "Next: check the draft at https://github.com/$Repo/releases and publish it."
